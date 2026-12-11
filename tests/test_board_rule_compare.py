"""RULE-COMPARE1: the board plan compares a rule the way ``pcb.rules.apply`` would rewrite it. A property the file
leaves out is reset by the writer to its default (impedance_driven false, check_connected_copper true,
relief_entries 4, via_style through-hole, ...), so the board's read-back value counts as stated when it equals
that default; a property the writer leaves alone when unstated (width ``*_ohm`` without ``preferred_ohm``) is not
compared. Board-only classes (the ECO's per-sheet component classes) are reported board-only, not as a change or
a warning. Fixture rows: the BENCH1R-1M pull (Bench1R.board-setup.1m.json) and ir6's Bench1R.board.json."""
from __future__ import annotations

import copy
import re
from pathlib import Path

import pytest

from etch_for_altium import etch_board

ROOT = Path(__file__).resolve().parents[1]


def _row(name, kind, properties, scope1="All", priority=1):
    return {"name": name, "kind": kind, "scope1": scope1, "scope2": "All", "enabled": True, "comment": "",
            "priority": priority, "properties": properties}


_REGION_MIL = "IsVia And InNet('GND') And InRegion(1051.1811mil, 460.6299mil, 1271.6535mil, 681.1024mil)"
_REGION_MM = "IsVia And InNet('GND') And InRegion(26.7mm, 11.7mm, 32.3mm, 17.3mm)"
_OHM = {"impedance_driven": False, "min_ohm": 50, "preferred_ohm": 50, "max_ohm": 50, "check_connected_copper": True}

#: The 1M pull (writers' shape): host-read properties the file does not state.
BOARD = {"rules": [
    _row("DiffPairsUSB_D", "differential-pairs-routing",
         {"impedance_driven": False, "max_gap_nm": 150000, "max_uncoupled_nm": 6350000, "max_width_nm": 200000,
          "min_gap_nm": 150000, "min_width_nm": 200000, "preferred_gap_nm": 150000, "preferred_width_nm": 200000},
         scope1="InDifferentialPair('USB_D')"),
    _row("PlaneConnect_U1_EP", "plane-connect",
         {"air_gap_nm": 254000, "connect_style": "direct", "expansion_nm": 508000, "relief_entries": 4,
          "relief_width_nm": 254000}, scope1=_REGION_MIL),
    _row("RoutingVias", "routing-via-style",
         {"max_diameter_nm": 599999, "max_hole_nm": 299999, "min_diameter_nm": 599999, "min_hole_nm": 299999,
          "preferred_diameter_nm": 599999, "preferred_hole_nm": 299999, "via_style": "through-hole"}),
    _row("Width", "width", {"max_nm": 1000001, "min_nm": 200000, "preferred_nm": 200000, **_OHM}, priority=3),
    _row("WidthPower", "width", {"max_nm": 1000000, "min_nm": 400000, "preferred_nm": 400000, **_OHM}, priority=2),
    _row("Width_U1_GND", "width", {"max_nm": 400000, "min_nm": 200000, "preferred_nm": 250000, **_OHM},
         scope1="InNet('GND') And InRegion(1051.1811mil, 460.6299mil, 1271.6535mil, 681.1024mil)"),
], "classes": [{"name": name, "kind": "component", "members": []} for name in ("MCU", "POWER", "TOP")]}


def _ir_row(name, kind, properties, scope1="All", priority=1):
    return {"name": name, "kind": kind, "scope1": scope1, "scope2": "All", "enabled": True, "priority": priority,
            "properties": properties}


#: ir6's rules (only what the source states).
IR6 = {"schema": etch_board.SCHEMA, "version": "1.0.0", "rules": [
    _ir_row("DiffPairsUSB_D", "differential-pairs-routing",
            {"max_gap_nm": 150000, "max_uncoupled_nm": 6350000, "max_width_nm": 200000, "min_gap_nm": 150000,
             "min_width_nm": 200000, "preferred_gap_nm": 150000, "preferred_width_nm": 200000},
            scope1="InDifferentialPair('USB_D')"),
    _ir_row("PlaneConnect_U1_EP", "plane-connect",
            {"air_gap_nm": 254000, "connect_style": "direct", "expansion_nm": 508000, "relief_width_nm": 254000},
            scope1=_REGION_MM),
    _ir_row("RoutingVias", "routing-via-style",
            {"max_diameter_nm": 600000, "max_hole_nm": 300000, "min_diameter_nm": 600000, "min_hole_nm": 300000,
             "preferred_diameter_nm": 600000, "preferred_hole_nm": 300000}),
    _ir_row("Width", "width", {"max_nm": 1000000, "min_nm": 200000, "preferred_nm": 200000}, priority=3),
    _ir_row("WidthPower", "width", {"max_nm": 1000000, "min_nm": 400000, "preferred_nm": 400000}, priority=2),
    _ir_row("Width_U1_GND", "width", {"max_nm": 400000, "min_nm": 200000, "preferred_nm": 250000},
            scope1="InNet('GND') And InRegion(26.7mm, 11.7mm, 32.3mm, 17.3mm)"),
], "classes": [{"name": "USB", "kind": "net", "members": ["USB_DP", "USB_DN"]}]}


def _rules_written(changes):
    return sorted(rule["name"] for rule in (changes.get("rules") or {}).get("write", []))


def test_bench1r_1m_pull_against_ir6_plans_no_rule_write():
    changes = etch_board.plan(copy.deepcopy(BOARD), copy.deepcopy(IR6))
    assert _rules_written(changes) == []
    assert "rules" not in changes


def _edit(name, **properties):
    desired = copy.deepcopy(IR6)
    rule = next(rule for rule in desired["rules"] if rule["name"] == name)
    for key, value in properties.items():
        if key in ("priority", "scope1"):
            rule[key] = value
        else:
            rule["properties"][key] = value
    return desired


@pytest.mark.parametrize("name,edit", [
    ("DiffPairsUSB_D", {"min_gap_nm": 125000}),                 # gap
    ("Width", {"min_nm": 150000}),                              # width
    ("PlaneConnect_U1_EP", {"relief_entries": 2}),              # a stated default-valued field
    ("RoutingVias", {"via_style": "blind-buried"}),
    ("Width", {"impedance_driven": True}),
    ("Width_U1_GND", {"scope1": "InNet('GND')"}),               # scope
])
def test_a_stated_change_still_plans_a_write(name, edit):
    assert _rules_written(etch_board.plan(copy.deepcopy(BOARD), _edit(name, **edit))) == [name]


def test_a_priority_change_still_plans_writes():
    desired = _edit("Width", priority=2)
    next(rule for rule in desired["rules"] if rule["name"] == "WidthPower")["priority"] = 3
    assert _rules_written(etch_board.plan(copy.deepcopy(BOARD), desired)) == ["Width", "WidthPower"]


def test_an_unstated_field_off_the_writer_default_plans_a_write():
    """The rewrite resets it (relief_entries 4), so a board value of 2 is a real difference."""
    board = copy.deepcopy(BOARD)
    next(rule for rule in board["rules"] if rule["name"] == "PlaneConnect_U1_EP")["properties"]["relief_entries"] = 2
    assert _rules_written(etch_board.plan(board, copy.deepcopy(IR6))) == ["PlaneConnect_U1_EP"]


def test_unstated_impedance_values_the_writer_keeps_are_not_compared():
    """Without preferred_ohm the writer leaves min/preferred/max_ohm at the board value."""
    board = copy.deepcopy(BOARD)
    for rule in board["rules"]:
        if rule["kind"] == "width":
            rule["properties"].update(min_ohm=40, preferred_ohm=75, max_ohm=90)
    assert _rules_written(etch_board.plan(board, copy.deepcopy(IR6))) == []


def test_board_only_classes_are_reported_board_only_not_as_a_warning():
    changes = etch_board.plan(copy.deepcopy(BOARD), copy.deepcopy(IR6))
    assert changes["board_only"] == {"classes": ["MCU", "POWER", "TOP"]}
    assert not any("classes" in warning for warning in changes["warnings"])
    assert [row["name"] for row in changes["classes"]] == ["USB"]


def test_format_apply_names_board_only_classes():
    lines = etch_board.format_apply({"file": "x.json", "pcb": "B.PcbDoc", "dry_run": True, "warnings": [],
                                     "planned": {}, "applied": [], "board_only": {"classes": ["MCU", "TOP"]}})
    assert any("board-only" in line and "MCU, TOP" in line for line in lines)


def test_writer_defaults_match_the_native_writer():
    """WRITER_DEFAULTS lists every fallback default of PcbRuleActions.cs (Bool/Int/CoordOr/named value)."""
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbRuleActions.cs").read_text(encoding="utf-8")
    body = source[source.index('case "width":'):source.index('"eRule_MaxMinWidth" =>')]
    found: dict[str, dict] = {}
    kinds: list[str] = []
    after_case = False
    for line in body.splitlines():
        labels = re.findall(r'case "([a-z0-9-]+)":', line)
        if labels:
            kinds = kinds + labels if after_case else labels  # stacked case labels share one body
            after_case = True
            continue
        after_case = False
        for key, value in re.findall(r'\b(?:Bool|Int|CoordOr)\(p, "([a-z0-9_]+)", ([a-z0-9]+)\)', line):
            parsed = {"true": True, "false": False}[value] if value in ("true", "false") else int(value)
            for kind in kinds:
                if not any(key in keys for keys in etch_board.WRITER_KEEPS.get(kind, {}).values()):  # conditional
                    found.setdefault(kind, {})[key] = parsed
    found.setdefault("routing-via-style", {})["via_style"] = "through-hole"
    found.setdefault("plane-connect", {})["connect_style"] = "relief"
    assert len(found) >= 12 and found["width"] == {"impedance_driven": False, "check_connected_copper": True}
    for kind, defaults in found.items():
        assert {key: etch_board.WRITER_DEFAULTS.get(kind, {}).get(key, "<missing>") for key in defaults} == defaults, kind
