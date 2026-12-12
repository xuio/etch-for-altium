"""STATERESTORE2: readback and cleanup of what a failed place kept for `etch state restore`.

`--status` reads only: journal present?, snapshot path + sha256 (recorded and actual), the journal's PcbDoc hash
against the current one, and what a restore would do. `--discard` lists the journal + snapshot it would remove and
removes them only with `--yes` (like `etch clean`); with nothing kept it refuses with STATE_RESTORE_NO_JOURNAL.
MCP twin: etch_state mode=restore|status|discard."""
from __future__ import annotations

import hashlib
import json

import pytest

from etch_for_altium import etch_board_place, etch_cli, mcp_server
from test_state_restore import _s2, _Failing
from test_board_place import RecordingBridge, _state_project
from types import SimpleNamespace


def _sha(data: bytes) -> str:
    return "sha256:" + hashlib.sha256(data).hexdigest()


def _files(path):
    return path.parent / etch_board_place.JOURNAL_FILE, path.parent / etch_board_place.SNAPSHOT_FILE


def test_status_reads_journal_snapshot_and_pcbdoc_and_says_restore_would_write(tmp_path):
    host, pcb, path, before, _error = _s2(tmp_path)
    journal, snapshot = _files(path)
    kept = (journal.read_bytes(), snapshot.read_bytes(), path.read_bytes())
    status = etch_board_place.restore_status(host, pcb)
    assert (journal.read_bytes(), snapshot.read_bytes(), path.read_bytes()) == kept  # read-only
    assert status["journal_present"] is True and status["journal"] == str(journal)
    assert status["snapshot"] == str(snapshot) and status["snapshot_present"] is True
    assert status["snapshot_sha256"] == status["journal_snapshot_sha256"] == _sha(before)
    assert status["pcbdoc_sha256"] == status["journal_pcbdoc_sha256"] == _sha(b"rolled-back pcbdoc bytes")
    assert status["pcbdoc_matches"] is True and status["error_code"] == "DESIGN_PCB_APPLY_ROLLED_BACK"
    assert status["would"] == "restore" and status["refusal"] is None


def test_status_names_the_refusal_when_the_pcbdoc_changed(tmp_path):
    host, pcb, path, _before, _error = _s2(tmp_path)
    (path.parent.parent / "B.PcbDoc").write_bytes(b"edited after the rollback")
    status = etch_board_place.restore_status(host, pcb)
    assert status["pcbdoc_matches"] is False and status["would"] == "refuse"
    assert status["refusal"] == "STATE_RESTORE_PCBDOC_CHANGED"


def test_status_names_the_refusal_for_a_missing_or_tampered_snapshot(tmp_path):
    host, pcb, path, _before, _error = _s2(tmp_path)
    _journal, snapshot = _files(path)
    snapshot.write_bytes(b'{"tampered":1}')
    assert etch_board_place.restore_status(host, pcb)["refusal"] == "STATE_RESTORE_SNAPSHOT_MISMATCH"
    snapshot.unlink()
    status = etch_board_place.restore_status(host, pcb)
    assert status["snapshot_present"] is False and status["snapshot_sha256"] is None
    assert status["refusal"] == "STATE_RESTORE_SNAPSHOT_MISSING"


def test_status_without_a_journal_is_not_an_error(tmp_path):
    project, _path = _state_project(tmp_path)
    host = _Failing(RecordingBridge(), SimpleNamespace(mode="local", state_dir=str(tmp_path / "s")))
    status = etch_board_place.restore_status(host, str(project / "B.PcbDoc"))
    assert status["journal_present"] is False and status["snapshot_present"] is False
    assert status["would"] == "nothing" and status["refusal"] == "STATE_RESTORE_NO_JOURNAL"


def test_discard_without_yes_lists_and_removes_nothing(tmp_path):
    host, pcb, path, before, _error = _s2(tmp_path)
    journal, snapshot = _files(path)
    summary = etch_board_place.discard_snapshot(host, pcb)
    assert summary["discarded"] is False
    assert [(row["path"], row["sha256"]) for row in summary["would_remove"]] == \
        [(str(journal), _sha(journal.read_bytes())), (str(snapshot), _sha(before))]
    assert journal.is_file() and snapshot.is_file()


def test_discard_with_yes_removes_journal_and_snapshot_and_leaves_state(tmp_path):
    host, pcb, path, _before, _error = _s2(tmp_path)
    journal, snapshot = _files(path)
    state = path.read_bytes()
    summary = etch_board_place.discard_snapshot(host, pcb, yes=True)
    assert summary["discarded"] is True and [row["path"] for row in summary["removed"]] == [str(journal), str(snapshot)]
    assert not journal.exists() and not snapshot.exists() and path.read_bytes() == state
    with pytest.raises(ValueError, match="^STATE_RESTORE_NO_JOURNAL"):
        etch_board_place.discard_snapshot(host, pcb, yes=True)


def test_discard_with_nothing_kept_refuses(tmp_path):
    project, _path = _state_project(tmp_path)
    host = _Failing(RecordingBridge(), SimpleNamespace(mode="local", state_dir=str(tmp_path / "s")))
    with pytest.raises(ValueError, match="^STATE_RESTORE_NO_JOURNAL"):
        etch_board_place.discard_snapshot(host, str(project / "B.PcbDoc"))


def test_format_lines_name_the_decision():
    status = {"pcb": "B.PcbDoc", "journal_present": True, "journal": "j", "snapshot": "s", "snapshot_present": True,
              "snapshot_sha256": "sha256:a", "journal_snapshot_sha256": "sha256:a", "pcbdoc_sha256": "sha256:b",
              "journal_pcbdoc_sha256": "sha256:b", "pcbdoc_matches": True, "error_code": "X", "written_at": "t",
              "state": "st", "would": "restore", "refusal": None}
    assert any("restore would write" in line for line in etch_board_place.format_status(status))
    discard = {"pcb": "B.PcbDoc", "discarded": False, "would_remove": [{"path": "j", "sha256": "sha256:c"}]}
    assert any("--yes" in line for line in etch_board_place.format_discard(discard))


def test_cli_parses_status_and_discard_and_keeps_them_apart():
    parser = etch_cli.build_parser()
    args = parser.parse_args(["state", "restore", "B.PrjPcb", "--status", "--json"])
    assert (args.status, args.discard, args.json) == (True, False, True)
    args = parser.parse_args(["state", "restore", "B.PrjPcb", "--discard", "--yes"])
    assert (args.status, args.discard, args.yes) == (False, True, True)
    with pytest.raises(SystemExit):
        parser.parse_args(["state", "restore", "B.PrjPcb", "--status", "--discard"])


def test_mcp_twin_etch_state_is_registered_with_the_three_modes():
    tool = next(tool for tool in mcp_server.TOOLS if tool["name"] == "etch_state")
    properties = tool["inputSchema"]["properties"]
    assert properties["mode"]["enum"] == ["restore", "status", "discard"]
    assert {"project", "pcb", "snapshot", "yes"} <= set(properties)
    assert tool["inputSchema"]["required"] == ["mode", "project"]


@pytest.mark.parametrize("mode", ["restore", "status", "discard"])
def test_mcp_twin_dispatches_each_mode_to_run_restore(mode, monkeypatch):
    seen = {}

    def fake(bridge, stager, project, **kwargs):
        seen.update(project=project, **kwargs)
        return {"pcb": "B.PcbDoc", "mode": kwargs["mode"]}

    monkeypatch.setattr(etch_board_place, "run_restore", fake)
    monkeypatch.setattr(mcp_server.etch_ops, "require_resolvable", lambda project: None)
    monkeypatch.setattr(mcp_server, "_stager", lambda bridge, log: object())
    reply = mcp_server._daily_state(object(), {"mode": mode, "project": "B.PrjPcb", "yes": True}, lambda line: None)
    assert reply["exit_code"] == 0 and seen["mode"] == mode and seen["project"] == "B.PrjPcb"
    assert seen["yes"] is True and seen["snapshot"] is None
