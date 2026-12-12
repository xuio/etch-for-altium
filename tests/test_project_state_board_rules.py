"""AUTH2 (H254 authority): the project state records each board design rule etch created on `etch board apply`, so a
later apply removes only rules etch made. The kind is a record (RECORDED_KINDS), never a design.pcb state-backed kind.
The C# twin (ProviderDataCli project-state-board-rules) writes the same canonical state bytes."""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from etch_for_altium import project_state
from test_project_state import StateTwin

PCB = "Main.PcbDoc"
WIDTH = {"name": "W_Power", "kind": "Width", "scope1": "InNet('VBUS')", "min_width": "0.3mm"}
CLEAR = {"name": "C_Hv", "kind": "Clearance", "scope1": "InNetClass('HV')", "scope2": "All"}


def test_board_rule_is_recorded_but_not_state_backed():
    assert project_state.BOARD_RULE in project_state.RECORDED_KINDS
    assert project_state.BOARD_RULE not in project_state.STATE_BACKED


def test_created_rules_get_rows_and_removed_rules_drop_them():
    state = project_state.with_board_rules(project_state.empty_state(), PCB, [WIDTH, CLEAR], [])
    assert state["serial"] == 1
    assert sorted(project_state.board_rules(state, "main.pcbdoc")) == ["C_Hv", "W_Power"]
    row = project_state.board_rules(state, PCB)["W_Power"]
    assert row["address"] == "board-rule/main.pcbdoc/W_Power" and row["kind"] == "Width" and row["native_id"] is None
    project_state.validate(json.loads(project_state.canonical(state)))
    after = project_state.with_board_rules(state, PCB, [], ["W_Power", "NotOurs"])
    assert list(project_state.board_rules(after, PCB)) == ["C_Hv"] and after["serial"] == 2
    assert project_state.board_rules(after, "Other.PcbDoc") == {}


def test_no_change_keeps_the_serial_and_the_fingerprint_ignores_rule_values():
    state = project_state.with_board_rules(project_state.empty_state(), PCB, [WIDTH], [])
    assert project_state.with_board_rules(state, PCB, [{**WIDTH, "min_width": "0.5mm"}], [])["serial"] == 1
    assert project_state.with_board_rules(state, PCB, [WIDTH], ["W_Power"])["serial"] == 1
    moved = project_state.with_board_rules(state, PCB, [{**WIDTH, "scope1": "InNet('VCC')"}], [])
    assert moved["serial"] == 2


def test_an_old_state_file_without_board_rule_rows_has_none():
    old = project_state.empty_state()
    old["resources"] = [{"address": "pcb/room/r1", "resource_type": "room", "ownership": "managed", "native_id": "U1",
                         "name": "R1", "last_applied_hash": "sha256:0"}]
    assert project_state.board_rules(project_state.validate(old), PCB) == {}


CASES = {
    "create": ([], [WIDTH, CLEAR], []),
    "remove": ([WIDTH, CLEAR], [], ["W_Power"]),
    "noop": ([WIDTH], [WIDTH], ["W_Power"]),
    "rescope": ([WIDTH], [{**WIDTH, "scope2": "InNet('GND')"}], []),
    # AUTH2F L1: a non-ASCII rule name in NFD (both write NFC) and a control character (the same escape)
    "nfd": ([], [{**WIDTH, "name": "Abstand_U\u0308\u00df"}, {**CLEAR, "name": "Tab\u001fName"}], []),
}


@pytest.mark.parametrize("case", sorted(CASES))
def test_csharp_twin_writes_the_same_state_bytes(case: str, tmp_path: Path):
    seed, created, removed = CASES[case]
    start = project_state.with_board_rules(project_state.empty_state(), PCB, seed, [])
    state_path, changes, py_out, cs_out = (tmp_path / name for name in ("state.json", "changes.json", "py.json", "cs.json"))
    state_path.write_text(project_state.canonical(start), encoding="utf-8")
    changes.write_text(json.dumps({"created": created, "removed": removed}))
    py_hash = project_state.write(py_out, project_state.with_board_rules(start, PCB, created, removed))
    reply = StateTwin(tmp_path, True)._cli("project-state-board-rules", "--state", state_path, "--pcb", PCB,
                                           "--changes", changes, "--output", cs_out)
    # Both writers put content_hash into the file (Python reads it back from there): full byte parity.
    assert cs_out.read_bytes() == py_out.read_bytes()
    assert json.loads(cs_out.read_text(encoding="utf-8"))["content_hash"] == py_hash
    assert json.loads(reply.strip().splitlines()[-1])["state_hash"] == py_hash


def test_csharp_twin_reads_a_1_0_0_file_and_refuses_a_newer_one(tmp_path: Path):
    """AUTH2F M3: the C# twin reads a 1.0.0 file and writes the current version (same bytes as Python); a version it
    does not know is refused with the update hint."""
    old = {**project_state.with_board_rules(project_state.empty_state(), PCB, [WIDTH], []), "version": "1.0.0"}
    state_path, changes, py_out, cs_out = (tmp_path / name for name in ("state.json", "changes.json", "py.json", "cs.json"))
    state_path.write_text(json.dumps(old), encoding="utf-8")
    changes.write_text(json.dumps({"created": [CLEAR], "removed": []}))
    project_state.write(py_out, project_state.with_board_rules(project_state.load(state_path), PCB, [CLEAR], []))
    twin = StateTwin(tmp_path, True)
    twin._cli("project-state-board-rules", "--state", state_path, "--pcb", PCB, "--changes", changes, "--output", cs_out)
    assert cs_out.read_bytes() == py_out.read_bytes() and json.loads(cs_out.read_text())["version"] == "1.1.0"
    state_path.write_text(json.dumps({**old, "version": "9.0.0"}), encoding="utf-8")
    with pytest.raises(AssertionError, match="PROJECT_STATE_INVALID: project state version '9.0.0'"):
        twin._cli("project-state-board-rules", "--state", state_path, "--pcb", PCB, "--changes", changes,
                  "--output", cs_out)
