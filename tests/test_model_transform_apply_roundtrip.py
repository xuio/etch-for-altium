"""Offline round trip of `etch model apply` against recorded host replies.

preview (plan: current != desired) -> apply ("applied", library written back) -> re-preview (current == desired:
re-plan is a no-op) -> repeat apply ("unchanged": nothing downloaded, local bytes kept).
"""
import hashlib
import json
from pathlib import Path

import pytest

from etch_for_altium import etch_daily, etch_model

RECORDED = json.loads((Path(__file__).parent / "fixtures" / "model_transform" / "recorded-apply-roundtrip.json").read_text(encoding="utf-8"))
PLAN_FIELDS = ("origin_internal", "rotation_deg", "model_rotation_deg", "model_dz_internal", "standoff_height_internal")


def _plan(receipt: dict, preview_id: str) -> list[dict]:
    """The change list the host builds from a receipt (ApplyPreviewed): expected = current, desired = preview."""
    preview = next(row for row in receipt["previews"] if row["id"] == preview_id)
    current = receipt["current_transform"]
    pending = [name for name in PLAN_FIELDS if current[name] != preview["transform"][name]]
    return [{"component": receipt["component"], "fields": pending}] if pending else []


class _Bridge:
    def __init__(self, reply: dict):
        self.reply, self.calls = reply, []

    def call(self, action: str, params: dict) -> dict:
        self.calls.append((action, params))
        return self.reply


class _Stager:
    def __init__(self):
        self.write_backs = []

    def write_back(self, staged, native_sha256):
        self.write_backs.append(native_sha256)
        return {"path": str(staged.local), "sha256": native_sha256}


def _run(monkeypatch, tmp_path, reply: dict, receipt: dict):
    library = tmp_path / "XFORM.PcbLib"
    library.write_bytes(b"pcblib bytes")
    stager = _Stager()
    staged = etch_daily.StagedFile(library, reply["path"], reply["native_sha256_before"], False)
    monkeypatch.setattr(etch_model, "_stage", lambda bridge, path: (stager, staged))
    local_receipt = tmp_path / "preview-receipt.json"
    local_receipt.write_text(json.dumps(receipt), encoding="utf-8")
    bridge = _Bridge(reply)
    result = etch_model.apply(bridge, library, [{"receipt": str(local_receipt), "id": "rot90"}])
    return result, bridge, stager, library


def test_plan_from_the_first_preview_changes_only_the_model_rotation():
    assert _plan(RECORDED["preview_before"], "rot90") == [{"component": "CONN-3P", "fields": ["model_rotation_deg"]}]


def test_apply_sends_the_host_receipt_and_writes_the_converged_library_back(monkeypatch, tmp_path):
    reply = RECORDED["apply_applied"]
    result, bridge, stager, _ = _run(monkeypatch, tmp_path, reply, RECORDED["preview_before"])
    action, params = bridge.calls[0]
    assert action == "library.model_transform.apply"
    assert params == {"path": reply["path"], "expected_sha256": reply["native_sha256_before"],
                      "items": [{"preview_receipt_path": RECORDED["preview_before"]["receipt_path"], "preview_id": "rot90"}]}
    assert stager.write_backs == [reply["native_sha256_after"]]
    assert result["status"] == "applied"
    assert result["changes"][0]["after"]["model_rotation_deg"] == [0, 0, 90]


def test_re_preview_after_apply_reads_the_applied_transform_so_re_plan_is_a_no_op():
    after = RECORDED["preview_after"]
    assert after["source"]["sha256"] == RECORDED["apply_applied"]["native_sha256_after"]
    applied = RECORDED["apply_applied"]["changes"][0]["after_transform"]
    assert all(after["current_transform"][name] == applied[name] for name in PLAN_FIELDS)
    assert _plan(after, "rot90") == []


def test_repeat_apply_is_unchanged_and_keeps_the_local_bytes(monkeypatch, tmp_path):
    result, _, stager, library = _run(monkeypatch, tmp_path, RECORDED["apply_unchanged"], RECORDED["preview_after"])
    assert result["status"] == "unchanged"
    assert stager.write_backs == []                       # nothing downloaded over the local library
    assert library.read_bytes() == b"pcblib bytes"
    assert result["local"]["unchanged"] is True
    assert result["changes"][0]["before"] == result["changes"][0]["after"]


def test_unchanged_reply_with_a_moved_hash_is_refused(monkeypatch, tmp_path):
    reply = dict(RECORDED["apply_unchanged"], native_sha256_after=hashlib.sha256(b"other").hexdigest())
    with pytest.raises(etch_daily.SlotConflict, match="unchanged"):
        _run(monkeypatch, tmp_path, reply, RECORDED["preview_after"])
