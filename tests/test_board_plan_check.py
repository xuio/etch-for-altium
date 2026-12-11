"""BOARD-PLAN-CHECK1: the offline board plan refuses rule priorities the writer would refuse (RULE_PRIORITY_INVALID
before any write), the design compiler refuses them with the source line, and the stackup compare ignores fields
the IR does not state (``is_stiffener`` false, a type-0 "no dielectric" read back for a null dielectric)."""
from __future__ import annotations

import copy

import pytest

from etch_for_altium import etch_board
from etch_for_altium.design import DesignError, Rule
from etch_for_altium.design.header import compile_header
from etch_for_altium.library_form import FormError


def _rule(name, kind="width", priority=None, **extra):
    row = {"name": name, "kind": kind, "scope1": "All", "scope2": "All", "enabled": True, "comment": "",
           "properties": {"min_nm": 100000, "preferred_nm": 200000, "max_nm": 300000}, **extra}
    if priority is not None:
        row["priority"] = priority
    return row


#: The board after BENCH1R-1L: only Altium's default rules (one Width at priority 1, one Clearance).
BOARD = {"rules": [_rule("Width", priority=1),
                   {"name": "Clearance", "kind": "clearance", "scope1": "All", "scope2": "All", "enabled": True,
                    "comment": "", "priority": 1, "properties": {"gap_nm": 254000}}]}


def _desired(*rules):
    return {"schema": etch_board.SCHEMA, "version": "1.0.0", "rules": list(rules)}


def test_width_priorities_4_3_2_with_the_native_default_removed_fail_offline():
    desired = _desired(_rule("Width", priority=4), _rule("WidthPower", priority=3), _rule("Width_U1_GND", priority=2))
    with pytest.raises(FormError) as caught:
        etch_board.plan(BOARD, desired)
    assert caught.value.code == "RULE_PRIORITY_INVALID"
    assert "Width: priority 4 is outside 1..3" in str(caught.value)


def test_width_priorities_3_2_1_plan_the_writes():
    desired = _desired(_rule("Width", priority=3), _rule("WidthPower", priority=2), _rule("Width_U1_GND", priority=1))
    changes = etch_board.plan(BOARD, desired)
    assert sorted(rule["name"] for rule in changes["rules"]["write"]) == ["Width", "WidthPower", "Width_U1_GND"]


def test_duplicate_priority_within_a_kind_fails_offline():
    desired = _desired(_rule("Width", priority=1), _rule("WidthPower", priority=2), _rule("Width_U1_GND", priority=2))
    with pytest.raises(FormError) as caught:
        etch_board.plan(BOARD, desired)
    assert caught.value.code == "RULE_PRIORITY_INVALID" and "priority 2" in str(caught.value)


def test_a_board_rule_that_stays_counts_in_n():
    # Width stays on the board (listed without a priority), so the kind has 3 rules and slot 3 is valid.
    desired = _desired(_rule("Width"), _rule("WidthPower", priority=3), _rule("Width_U1_GND", priority=2))
    changes = etch_board.plan(BOARD, desired)
    assert sorted(rule["name"] for rule in changes["rules"]["write"]) == ["WidthPower", "Width_U1_GND"]
    desired["rules"][1]["priority"] = 4
    with pytest.raises(FormError, match="WidthPower: priority 4 is outside 1..3"):
        etch_board.plan(BOARD, desired)


def test_a_kept_native_rule_of_another_kind_does_not_count():
    # Clearance is kept (BOARD_RULE_KEPT_NATIVE); it is not a Width rule, so Width n = 2 (W2 + the kept default
    # Width, AUTH1: Altium's default-named rule stays when the file leaves it out).
    with pytest.raises(FormError, match="W2: priority 3 is outside 1..2"):
        etch_board.plan(BOARD, _desired(_rule("W2", priority=3)))


def test_a_file_without_a_rules_section_is_not_checked():
    assert "rules" not in etch_board.plan(BOARD, {"schema": etch_board.SCHEMA, "version": "1.0.0"})


def _header(*rules):
    return compile_header(type("B", (), {"unit": "mm", "rules": list(rules)})())


def test_source_priorities_outside_the_kind_are_a_design_error_with_the_source_line():
    with pytest.raises(DesignError) as caught:
        _header(Rule("Width", "width", priority=4, min="0.1mm", preferred="0.2mm", max="0.3mm"),
                Rule("WidthPower", "width", priority=3, min="0.1mm", preferred="0.2mm", max="0.3mm"),
                Rule("Width_U1_GND", "width", priority=2, min="0.1mm", preferred="0.2mm", max="0.3mm"))
    assert caught.value.code == "RULE_PRIORITY_INVALID"
    (finding,) = caught.value.findings
    assert finding["code"] == "RULE_PRIORITY_INVALID" and "Width: priority 4 is outside 1..3" in finding["message"]
    line = _line_of('Rule("Width", "width", priority=4')
    assert finding["source"].endswith(f"{__file__.rsplit('/', 1)[-1]}:{line}")


def test_source_duplicate_priority_is_a_design_error():
    with pytest.raises(DesignError) as caught:
        _header(Rule("A", "width", priority=1), Rule("B", "width", priority=1), Rule("C", "clearance", priority=1))
    assert caught.value.code == "RULE_PRIORITY_INVALID" and "B: priority 1 is already given to A" in str(caught.value)


def test_source_priorities_per_kind_are_independent():
    header = _header(Rule("A", "width", priority=2), Rule("B", "width", priority=1), Rule("C", "clearance", priority=1))
    assert sorted(r["priority"] for r in header["rules"]) == [1, 1, 2]


def _line_of(text: str) -> int:
    with open(__file__, encoding="utf-8") as handle:
        return next(n for n, line in enumerate(handle, 1) if text in line and "_line_of" not in line)


#: BENCH1R ir5 stackup as the design compiler emits it (Bottom dielectric null; no is_stiffener).
IR5_STACKUP = [
    {"name": "Top Layer", "layer_kind": "eV6_TopLayer", "copper_thickness_nm": 35000,
     "dielectric": {"dielectric_constant": 4.4, "height_nm": 200000, "loss_tangent": 0.0, "material": "FR-4", "type": 2}},
    {"name": "GND1", "layer_kind": "eV6_InternalPlane1", "copper_thickness_nm": 15200,
     "dielectric": {"dielectric_constant": 4.6, "height_nm": 1065000, "loss_tangent": 0.0, "material": "FR-4", "type": 1}},
    {"name": "GND2", "layer_kind": "eV6_InternalPlane2", "copper_thickness_nm": 15200,
     "dielectric": {"dielectric_constant": 4.4, "height_nm": 200000, "loss_tangent": 0.0, "material": "FR-4", "type": 2}},
    {"name": "Bottom Layer", "layer_kind": "eV6_BottomLayer", "copper_thickness_nm": 35000, "dielectric": None}]


def _read_back(layer_id, name, kind, copper, dielectric):
    return {"name": name, "layer_kind": kind, "layer_id": layer_id, "copper_thickness_nm": copper,
            "dielectric": {"material": "FR-4", "is_stiffener": False, "loss_tangent": 0, **dielectric}}


#: pcb.board_setup.inspect on Bench1R after BENCH1R-1K/1L (job ff2c): is_stiffener false everywhere, Bottom type 0.
INSPECTED_STACKUP = [
    _read_back(1, "Top Layer", "eV6_TopLayer", 35001, {"height_nm": 200000, "dielectric_constant": 4.4, "type": 2}),
    _read_back(39, "GND1", "eV6_InternalPlane1", 15199, {"height_nm": 1064999, "dielectric_constant": 4.6, "type": 1}),
    _read_back(40, "GND2", "eV6_InternalPlane2", 15199, {"height_nm": 200000, "dielectric_constant": 4.4, "type": 2}),
    _read_back(32, "Bottom Layer", "eV6_BottomLayer", 35001, {"height_nm": 320040, "dielectric_constant": 4.8, "type": 0})]


def test_bench1r_stackup_read_back_plans_no_stackup_change():
    current = {"stackup": copy.deepcopy(INSPECTED_STACKUP)}
    desired = {"schema": etch_board.SCHEMA, "version": "1.0.0", "stackup": copy.deepcopy(IR5_STACKUP)}
    assert etch_board.plan(current, desired) == {"warnings": []}
    assert etch_board.same_stackup(etch_board.expand(desired, current)["stackup"], current["stackup"])


def test_stated_stackup_differences_still_plan_a_change():
    current = {"stackup": copy.deepcopy(INSPECTED_STACKUP)}
    for change in ({"is_stiffener": True}, {"type": 1}, {"dielectric_constant": 4.5}):
        stackup = copy.deepcopy(IR5_STACKUP)
        stackup[0]["dielectric"].update(change)
        assert "stackup" in etch_board.plan(current, {"schema": etch_board.SCHEMA, "stackup": stackup}), change
    real_bottom = copy.deepcopy(IR5_STACKUP)
    real_bottom[3]["dielectric"] = dict(IR5_STACKUP[0]["dielectric"])
    assert "stackup" in etch_board.plan(current, {"schema": etch_board.SCHEMA, "stackup": real_bottom})
