"""STATERESTORE1: when design.pcb.apply rolled the PcbDoc back and the project state restore then failed (AUTH1 S2),
apply keeps the pre-apply state snapshot next to the state file with a journal (snapshot hash + the rolled-back
PcbDoc hash) and names both in the error; `etch state restore` writes it back only when both hashes still match."""
from __future__ import annotations

import hashlib
import json
from types import SimpleNamespace

import pytest

from etch_for_altium import etch_board_place, etch_errors, project_state
from etch_for_altium.managed_bridge import ManagedBridgeError
from test_board_place import MM, RecordingBridge, _state_project, bundle, declared


def _sha(data: bytes) -> str:
    return "sha256:" + hashlib.sha256(data).hexdigest()


class _Failing(etch_board_place.BridgeHost):
    """apply changes state.json (the Worker's own state write), then the Worker answers rolled back; the restore
    of the state file raises (S2)."""
    restore_fails = True

    def pull(self, native_pcb):
        return bundle()

    def plan(self, native_pcb, collections):
        return {"plan_id": "p1"}

    def apply(self, native_pcb, collections, planned):
        path = project_state.default_state_path(native_pcb)
        path.write_text(path.read_text().replace('"serial":0', '"serial":3'))
        raise ManagedBridgeError(500, {"error": {"code": "DESIGN_PCB_APPLY_ROLLED_BACK", "message": "rolled back"}})

    def restore_state(self, native_pcb, snapshot):
        if self.restore_fails:
            raise OSError("injected restore failure")
        return super().restore_state(native_pcb, snapshot)


def _s2(tmp_path):
    """Runs a place that hits S2; returns (host, pcb, state path, state bytes before, raised error)."""
    project, path = _state_project(tmp_path)
    (project / "B.PcbDoc").write_bytes(b"rolled-back pcbdoc bytes")
    before = path.read_bytes()
    host = _Failing(RecordingBridge(), SimpleNamespace(mode="local", state_dir=str(tmp_path / "s")))
    placement = tmp_path / "B.placement.json"
    placement.write_text(json.dumps(declared(("U1", (2 * MM, 3 * MM), 0, "top"))))
    pcb = str(project / "B.PcbDoc")
    with pytest.raises(ManagedBridgeError) as raised:
        etch_board_place.place(host, pcb, placement=placement)
    return host, pcb, path, before, raised.value


def test_s2_keeps_the_snapshot_and_a_journal_next_to_the_state_file(tmp_path):
    host, pcb, path, before, error = _s2(tmp_path)
    snapshot = path.parent / etch_board_place.SNAPSHOT_FILE
    journal_path = path.parent / etch_board_place.JOURNAL_FILE
    assert snapshot.read_bytes() == before
    journal = json.loads(journal_path.read_text())
    assert journal["schema"] == etch_board_place.JOURNAL_SCHEMA
    assert journal["snapshot"] == str(snapshot) and journal["snapshot_sha256"] == _sha(before)
    assert journal["pcbdoc_sha256"] == _sha(b"rolled-back pcbdoc bytes")
    assert journal["state_sha256"] == _sha(path.read_bytes()) != _sha(before)
    assert journal["error_code"] == "DESIGN_PCB_APPLY_ROLLED_BACK"
    assert not list(path.parent.glob("*.tmp"))
    notes = " ".join(error.__notes__)
    assert str(snapshot) in notes and _sha(before) in notes and "etch state restore" in notes


def test_restore_writes_the_snapshot_back_when_both_hashes_match(tmp_path):
    host, pcb, path, before, _error = _s2(tmp_path)
    host.restore_fails = False
    summary = etch_board_place.restore_snapshot(host, pcb)
    assert path.read_bytes() == before
    assert summary["restored"] is True and summary["state_sha256"] == _sha(before)
    assert not (path.parent / etch_board_place.JOURNAL_FILE).exists()
    assert not (path.parent / etch_board_place.SNAPSHOT_FILE).exists()


def test_restore_accepts_an_explicit_snapshot_with_the_journal_hash(tmp_path):
    host, pcb, path, before, _error = _s2(tmp_path)
    host.restore_fails = False
    copy = tmp_path / "copy.bin"
    copy.write_bytes(before)
    (path.parent / etch_board_place.SNAPSHOT_FILE).unlink()
    etch_board_place.restore_snapshot(host, pcb, snapshot=copy)
    assert path.read_bytes() == before


def test_restore_without_a_journal_refuses(tmp_path):
    project, path = _state_project(tmp_path)
    host = _Failing(RecordingBridge(), SimpleNamespace(mode="local", state_dir=str(tmp_path / "s")))
    with pytest.raises(ValueError, match="^STATE_RESTORE_NO_JOURNAL"):
        etch_board_place.restore_snapshot(host, str(project / "B.PcbDoc"))


def test_restore_refuses_a_snapshot_whose_hash_differs_from_the_journal(tmp_path):
    host, pcb, path, _before, _error = _s2(tmp_path)
    host.restore_fails = False
    moved = path.read_bytes()
    (path.parent / etch_board_place.SNAPSHOT_FILE).write_bytes(b'{"tampered":1}')
    with pytest.raises(ValueError, match="^STATE_RESTORE_SNAPSHOT_MISMATCH"):
        etch_board_place.restore_snapshot(host, pcb)
    assert path.read_bytes() == moved


def test_restore_refuses_a_missing_snapshot(tmp_path):
    host, pcb, path, _before, _error = _s2(tmp_path)
    (path.parent / etch_board_place.SNAPSHOT_FILE).unlink()
    with pytest.raises(ValueError, match="^STATE_RESTORE_SNAPSHOT_MISSING"):
        etch_board_place.restore_snapshot(host, pcb)


def test_restore_refuses_when_the_pcbdoc_changed_since_the_rollback(tmp_path):
    host, pcb, path, _before, _error = _s2(tmp_path)
    host.restore_fails = False
    moved = path.read_bytes()
    (path.parent.parent / "B.PcbDoc").write_bytes(b"edited after the rollback")
    with pytest.raises(ValueError, match="^STATE_RESTORE_PCBDOC_CHANGED"):
        etch_board_place.restore_snapshot(host, pcb)
    assert path.read_bytes() == moved


@pytest.mark.parametrize("code", ["STATE_RESTORE_NO_JOURNAL", "STATE_RESTORE_SNAPSHOT_MISSING",
                                  "STATE_RESTORE_SNAPSHOT_MISMATCH", "STATE_RESTORE_PCBDOC_CHANGED"])
def test_restore_codes_are_registered(code):
    assert code in etch_errors.CODES and etch_errors.resolve(code) == etch_errors.CODES[code]


def test_cli_parses_state_restore():
    from etch_for_altium import etch_cli
    args = etch_cli.build_parser().parse_args(["state", "restore", "B.PrjPcb", "--snapshot", "s.json", "--pcb", "B"])
    assert (args.command, args.state_mode, args.project, args.snapshot, args.pcb) == \
        ("state", "restore", "B.PrjPcb", "s.json", "B")
