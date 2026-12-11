"""BOARD-RULES-KEEP1: `etch board apply` section semantics and Altium's re-created default rules.

Live probe (par5, jobs 73a24a3b/a1dcdce5/769f9f1f/0b371f9a/76f3c892): removing a rule while its kind keeps another
rule holds after save/reopen; removing the last rule of a default kind (e.g. NetAntennae, or the last width rule)
leaves Altium's default rule of that kind on the reopened board. So a section absent from board.json plans nothing,
``[]`` removes what etch may remove, and the last rule of a default kind is kept with BOARD_RULE_KEPT_NATIVE.
"""
import pytest

from etch_for_altium import etch_board, etch_errors


def _rule(name, kind, **extra):
    return {"name": name, "kind": kind, "scope1": "All", "scope2": "All", "enabled": True, "comment": "",
            "properties": {"tolerance_nm": 0}, **extra}


CURRENT = {"stackup": [], "rules": [_rule("NetAntennae", "net-antennae"), _rule("Width", "width"),
                                    _rule("GndWidth", "width"), _rule("Tight", "matched-lengths")],
           "classes": [{"name": "PWR", "kind": "net", "members": ["GND"]}], "impedance_profiles": [],
           "drill_pairs": []}


def test_absent_sections_plan_no_rows():
    changes = etch_board.plan(CURRENT, {"schema": etch_board.SCHEMA})
    assert changes == {"warnings": []}


def test_empty_rules_removes_removable_and_keeps_native_defaults():
    changes = etch_board.plan(CURRENT, {"schema": etch_board.SCHEMA, "rules": []})
    # width keeps its Altium default-named rule, net-antennae its only rule; matched-lengths has no default
    assert changes["rules"] == {"write": [], "remove": ["GndWidth", "Tight"]}
    [warning] = [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]
    assert "NetAntennae" in warning and "Width" in warning and "GndWidth" not in warning


def test_kind_kept_by_desired_rule_still_keeps_the_default():
    # AUTH1: Altium's default-named rule is never removed by omission, even when the file declares its kind
    desired = {"schema": etch_board.SCHEMA, "rules": [_rule("GndWidth", "width"), _rule("NetAntennae", "net-antennae")]}
    changes = etch_board.plan(CURRENT, desired)
    assert changes["rules"]["remove"] == ["Tight"]
    [warning] = [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]
    assert warning.endswith(": Width")


def test_remove_rules_names_a_default_for_removal():
    desired = {"schema": etch_board.SCHEMA, "rules": [_rule("GndWidth", "width"), _rule("NetAntennae", "net-antennae")],
               "remove_rules": ["Width"]}
    changes = etch_board.plan(CURRENT, desired)
    assert changes["rules"]["remove"] == ["Tight", "Width"]
    assert not [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]


def test_bench_5h_declared_plane_connect_keeps_the_catch_all_default():
    # BENCH1R 3E/5H: the file declares a PlaneConnect rule; the board also has Altium's catch-all default
    current = {**CURRENT, "rules": [_rule("PlaneConnect", "plane-connect"), _rule("PlaneConnect_U1_EP", "plane-connect"),
                                    _rule("PolygonConnect", "polygon-connect"), _rule("Width", "width")]}
    desired = {"schema": etch_board.SCHEMA, "rules": [_rule("PlaneConnect_U1_EP", "plane-connect"),
                                                      _rule("PolygonConnect_GND", "polygon-connect"),
                                                      _rule("Width", "width")]}
    changes = etch_board.plan(current, desired)
    assert changes["rules"]["remove"] == []
    assert [rule["name"] for rule in changes["rules"]["write"]] == ["PolygonConnect_GND"]
    assert any(line.startswith("BOARD_RULE_KEPT_NATIVE") and line.endswith("PlaneConnect, PolygonConnect")
               for line in changes["warnings"])


@pytest.mark.parametrize("extra, message", [
    ({"remove_rules": ["Nope"]}, "not on the board"),
    ({"remove_rules": ["Width"], "rules": [_rule("Width", "width")]}, "also declares"),
    ({"remove_rules": "Width"}, "list of rule names"),
])
def test_remove_rules_refused(extra, message):
    desired = {"schema": etch_board.SCHEMA, "rules": [], **extra}
    with pytest.raises(ValueError, match=message):
        etch_board.plan(CURRENT, desired)


def test_remove_rules_without_rules_section_refused():
    with pytest.raises(ValueError, match="needs the rules section"):
        etch_board.plan(CURRENT, {"schema": etch_board.SCHEMA, "remove_rules": ["Width"]})


def test_only_rule_of_default_kind_under_another_name_is_kept():
    current = {**CURRENT, "rules": [_rule("MyWidth", "width")]}
    changes = etch_board.plan(current, {"schema": etch_board.SCHEMA, "rules": []})
    assert "rules" not in changes
    assert any(line.startswith("BOARD_RULE_KEPT_NATIVE") and "MyWidth" in line for line in changes["warnings"])


def test_absent_classes_section_warns_nothing_and_empty_list_warns():
    assert etch_board.plan(CURRENT, {"schema": etch_board.SCHEMA})["warnings"] == []
    changes = etch_board.plan(CURRENT, {"schema": etch_board.SCHEMA, "classes": []})
    assert "PWR" in changes["board_only"]["classes"]  # RULE-COMPARE1: board-only, not a warning


def test_kept_native_code_is_registered():
    assert "BOARD_RULE_KEPT_NATIVE" in etch_errors.CODES
