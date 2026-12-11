"""RULE-PRIORITY1: rule priority is part of a rule, so pcb.rules.apply writes it and the board pull reads it.

AD26's managed IPCB_Rule has Priority() and no setter; a rule added to the board lands at the top of its kind and
Altium renumbers the others. The writer therefore re-adds the rules of a kind in the planned order
(PcbRulePriorityCore.Order) and compares the stored order per kind after save/reopen.
"""
from __future__ import annotations

import copy
from pathlib import Path

from providerdata_cli import run_json

from etch_for_altium import etch_board

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _order(current, wanted):
    return run_json("pcb-rule-priority-order", [{"current": current, "wanted": wanted}])[0]


def test_requested_priorities_take_their_slots_and_the_rest_keep_their_order():
    row = _order(["A", "B", "C", "D"], {"D": 1, "A": 3})
    assert row["failure"] is None
    assert row["order"] == ["D", "B", "A", "C"]


def test_nothing_requested_keeps_the_stored_order():
    assert _order(["A", "B"], {})["order"] == ["A", "B"]


def test_invalid_priorities_are_named_refusals():
    for wanted in ({"A": 0}, {"A": 3}, {"A": 1, "B": 1}, {"X": 1}):
        row = _order(["A", "B"], wanted)
        assert row["order"] is None and row["failure"]["code"] == "RULE_PRIORITY_INVALID", wanted


def test_request_validation_accepts_priority_and_readback_carries_it():
    rules = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
    assert '"enabled", "comment", "priority", "properties"' in rules
    assert "priority = rule.Priority()" in rules            # pcb.board_setup.inspect rows
    assert "PcbRulePriorityCore.Order(" in rules
    assert "RULE_PRIORITY_READBACK_MISMATCH" in rules


def test_priority_codes_are_registered():
    from etch_for_altium import etch_errors

    docs = (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")
    for code in ("RULE_PRIORITY_INVALID", "RULE_PRIORITY_READBACK_MISMATCH"):
        assert code in etch_errors.CODES and code in docs


BOARD = {"schema": etch_board.SCHEMA, "rules": [
    {"name": "W", "kind": "width", "scope1": "All", "scope2": "All", "enabled": True, "comment": "", "priority": 2,
     "properties": {"min_nm": 100000, "preferred_nm": 200000, "max_nm": 300000}},
    {"name": "WR", "kind": "width", "scope1": "InRegion(0mil, 0mil, 100mil, 100mil)", "scope2": "All", "enabled": True,
     "comment": "", "priority": 1, "properties": {"min_nm": 100000, "preferred_nm": 400000, "max_nm": 500000}}]}


def test_priority_change_alone_is_a_planned_rule_change():
    desired = copy.deepcopy(BOARD)
    desired["rules"][0]["priority"], desired["rules"][1]["priority"] = 1, 2
    changes = etch_board.plan(BOARD, desired)
    assert sorted(rule["name"] for rule in changes["rules"]["write"]) == ["W", "WR"]
    assert all("priority" in rule for rule in changes["rules"]["write"])


def test_same_priorities_plan_nothing_and_a_file_without_priority_keeps_the_board_order():
    assert etch_board.plan(BOARD, copy.deepcopy(BOARD)) == {"warnings": []}
    desired = copy.deepcopy(BOARD)
    for rule in desired["rules"]:
        del rule["priority"]
    assert etch_board.plan(BOARD, desired) == {"warnings": []}
