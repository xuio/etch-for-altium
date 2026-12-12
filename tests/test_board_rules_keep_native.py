"""BOARD-RULES-KEEP1: `etch board apply` section semantics and Altium's re-created default rules.

Live probe (par5, jobs 73a24a3b/a1dcdce5/769f9f1f/0b371f9a/76f3c892): removing a rule while its kind keeps another
rule holds after save/reopen; removing the last rule of a default kind (e.g. NetAntennae, or the last width rule)
leaves Altium's default rule of that kind on the reopened board. So a section absent from board.json plans nothing,
``[]`` removes what etch may remove, and the last rule of a default kind is kept with BOARD_RULE_KEPT_NATIVE.
"""
import pytest

from etch_for_altium import etch_board, etch_errors, project_state


def _rule(name, kind, **extra):
    return {"name": name, "kind": kind, "scope1": "All", "scope2": "All", "enabled": True, "comment": "",
            "properties": {"tolerance_nm": 0}, **extra}


CURRENT = {"stackup": [], "rules": [_rule("NetAntennae", "net-antennae"), _rule("Width", "width"),
                                    _rule("GndWidth", "width"), _rule("Tight", "matched-lengths")],
           "classes": [{"name": "PWR", "kind": "net", "members": ["GND"]}], "impedance_profiles": [],
           "drill_pairs": []}


def _owned(current):
    """AUTH2: every rule on the board recorded as etch-created, so the AUTH1 keep rules are what is under test."""
    return {rule["name"]: _row(rule) for rule in current.get("rules") or []}


def _row(rule):
    """The board-rule row `etch board apply` records for a rule it created (kind + scopes fingerprint, AUTH2F M1)."""
    return project_state.board_rule_row("Main.PcbDoc", {**rule, **etch_board.rule_identity(rule)})


def _plan(current, desired, owned=None):
    return etch_board.plan(current, desired, _owned(current) if owned is None else owned)

def test_absent_sections_plan_no_rows():
    changes = _plan(CURRENT, {"schema": etch_board.SCHEMA})
    assert changes == {"warnings": []}


def test_empty_rules_removes_removable_and_keeps_native_defaults():
    changes = _plan(CURRENT, {"schema": etch_board.SCHEMA, "rules": []})
    # width keeps its Altium default-named rule, net-antennae its only rule; matched-lengths has no default
    assert changes["rules"] == {"write": [], "remove": ["GndWidth", "Tight"]}
    [warning] = [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]
    assert "NetAntennae" in warning and "Width" in warning and "GndWidth" not in warning


def test_kind_kept_by_desired_rule_still_keeps_the_default():
    # AUTH1: Altium's default-named rule is never removed by omission, even when the file declares its kind
    desired = {"schema": etch_board.SCHEMA, "rules": [_rule("GndWidth", "width"), _rule("NetAntennae", "net-antennae")]}
    changes = _plan(CURRENT, desired)
    assert changes["rules"]["remove"] == ["Tight"]
    [warning] = [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]
    assert warning.endswith(": Width")


def test_remove_rules_names_a_default_for_removal():
    desired = {"schema": etch_board.SCHEMA, "rules": [_rule("GndWidth", "width"), _rule("NetAntennae", "net-antennae")],
               "remove_rules": ["Width"]}
    changes = _plan(CURRENT, desired)
    assert changes["rules"]["remove"] == ["Tight", "Width"]
    assert not [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]


def test_bench_5h_declared_plane_connect_keeps_the_catch_all_default():
    # BENCH1R 3E/5H: the file declares a PlaneConnect rule; the board also has Altium's catch-all default
    current = {**CURRENT, "rules": [_rule("PlaneConnect", "plane-connect"), _rule("PlaneConnect_U1_EP", "plane-connect"),
                                    _rule("PolygonConnect", "polygon-connect"), _rule("Width", "width")]}
    desired = {"schema": etch_board.SCHEMA, "rules": [_rule("PlaneConnect_U1_EP", "plane-connect"),
                                                      _rule("PolygonConnect_GND", "polygon-connect"),
                                                      _rule("Width", "width")]}
    changes = _plan(current, desired)
    assert changes["rules"]["remove"] == []
    assert [rule["name"] for rule in changes["rules"]["write"]] == ["PolygonConnect_GND"]
    assert any(line.startswith("BOARD_RULE_KEPT_NATIVE") and line.endswith("PlaneConnect, PolygonConnect")
               for line in changes["warnings"])


@pytest.mark.parametrize("extra, message", [
    ({"remove_rules": ["Width"], "rules": [_rule("Width", "width")]}, "also declares"),
    ({"remove_rules": "Width"}, "list of rule names"),
])
def test_remove_rules_refused(extra, message):
    desired = {"schema": etch_board.SCHEMA, "rules": [], **extra}
    with pytest.raises(ValueError, match=message):
        _plan(CURRENT, desired)


def test_remove_rules_without_rules_section_refused():
    with pytest.raises(ValueError, match="needs the rules section"):
        _plan(CURRENT, {"schema": etch_board.SCHEMA, "remove_rules": ["Width"]})


def test_only_rule_of_default_kind_under_another_name_is_kept():
    current = {**CURRENT, "rules": [_rule("MyWidth", "width")]}
    changes = _plan(current, {"schema": etch_board.SCHEMA, "rules": []})
    assert "rules" not in changes
    assert any(line.startswith("BOARD_RULE_KEPT_NATIVE") and "MyWidth" in line for line in changes["warnings"])


def test_absent_classes_section_warns_nothing_and_empty_list_warns():
    assert _plan(CURRENT, {"schema": etch_board.SCHEMA})["warnings"] == []
    changes = _plan(CURRENT, {"schema": etch_board.SCHEMA, "classes": []})
    assert "PWR" in changes["board_only"]["classes"]  # RULE-COMPARE1: board-only, not a warning


def test_kept_native_code_is_registered():
    assert "BOARD_RULE_KEPT_NATIVE" in etch_errors.CODES


def test_auth1fix_s3_remove_rules_name_already_gone_is_a_reported_no_op():
    """AUTH1FIX S3: the second apply of a file with remove_rules plans nothing and says the name is already gone."""
    desired = {"schema": etch_board.SCHEMA, "rules": [_rule("GndWidth", "width"), _rule("NetAntennae", "net-antennae")],
               "remove_rules": ["Width"]}
    first = _plan(CURRENT, desired)
    assert first["rules"]["remove"] == ["Tight", "Width"]
    after = {**CURRENT, "rules": [rule for rule in CURRENT["rules"] if rule["name"] not in ("Tight", "Width")]}
    second = _plan(after, desired)
    assert "rules" not in second
    assert any(line.startswith("remove_rules: not on the board") and line.endswith(": Width")
               for line in second["warnings"])


def test_auth1fix_s4_named_last_rule_of_a_default_kind_is_refused():
    """AUTH1FIX S4: naming the only rule of a kind Altium re-creates is refused, never dropped silently."""
    current = {**CURRENT, "rules": [_rule("PlaneConnect", "plane-connect")]}
    with pytest.raises(ValueError, match=r"last rule of a kind Altium re-creates.*PlaneConnect \(plane-connect"):
        _plan(current, {"schema": etch_board.SCHEMA, "rules": [], "remove_rules": ["PlaneConnect"]})


def test_auth1fix_s4_named_rule_is_honoured_when_another_of_its_kind_stays():
    current = {**CURRENT, "rules": [_rule("Width", "width"), _rule("MyWidth", "width")]}
    changes = _plan(current, {"schema": etch_board.SCHEMA, "rules": [], "remove_rules": ["Width"]})
    assert changes["rules"]["remove"] == ["Width"]
    [warning] = [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]
    assert warning.endswith("remove_rules cannot remove it): MyWidth") and "name one under" not in warning


def test_auth1fix3_n5_unnamed_sibling_keeps_the_remove_rules_advice():
    """AUTH1FIX3 N5: Width and MyWidth, neither named: Width is kept, and naming it under remove_rules would work
    (MyWidth would be kept instead), so the warning gives that advice, not "cannot remove it"."""
    current = {**CURRENT, "rules": [_rule("Width", "width"), _rule("MyWidth", "width")]}
    changes = _plan(current, {"schema": etch_board.SCHEMA, "rules": []})   # AUTH2: both recorded as etch-created
    assert changes["rules"]["remove"] == ["MyWidth"]
    [warning] = [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]
    assert "name one under remove_rules" in warning and warning.endswith(": Width")
    assert "cannot remove" not in warning


def test_auth1fix_s4_warning_splits_removable_defaults_from_last_rules():
    """AUTH1FIX S4: the remove_rules advice is given only for rules remove_rules can remove."""
    desired = {"schema": etch_board.SCHEMA, "rules": [_rule("GndWidth", "width")]}
    [warning] = [line for line in _plan(CURRENT, desired)["warnings"]
                 if line.startswith("BOARD_RULE_KEPT_NATIVE")]
    removable, last = warning.split("; the last rule")
    assert "name one under remove_rules" in removable and removable.endswith(": Width")
    assert "cannot remove" in last and last.endswith(": NetAntennae")


def test_auth1fix_s5_board_outline_clearance_default_is_kept():
    """AUTH1FIX S5: Altium's catch-all BoardOutlineClearance is a native default like PlaneConnect (BENCH1R 5H)."""
    current = {**CURRENT, "rules": [_rule("BoardOutlineClearance", "board-outline-clearance"),
                                    _rule("BoardOutlineClearance_x", "board-outline-clearance")]}
    desired = {"schema": etch_board.SCHEMA, "rules": [_rule("BoardOutlineClearance_x", "board-outline-clearance")]}
    changes = _plan(current, desired)
    assert changes.get("rules", {}).get("remove", []) == []
    assert "board-outline-clearance" in etch_board.NATIVE_DEFAULT_RULES


# AUTH2 (H254 authority): only rules etch created are removed by omission.
_USER = {"stackup": [], "rules": [_rule("Mine", "matched-lengths"), _rule("Theirs", "matched-lengths"),
                                  _rule("Width", "width")], "classes": [], "impedance_profiles": [], "drill_pairs": []}


def test_auth2_created_then_left_out_is_removed():
    changes = _plan(_USER, {"schema": etch_board.SCHEMA, "rules": [_rule("Theirs", "matched-lengths"),
                                                                   _rule("Width", "width")]},
                    {"Mine": _row(_rule("Mine", "matched-lengths"))})
    assert changes["rules"]["remove"] == ["Mine"]
    assert not [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]


def test_auth2_user_rule_left_out_is_kept_with_a_warning():
    changes = _plan(_USER, {"schema": etch_board.SCHEMA, "rules": [_rule("Width", "width")]},
                    {"Mine": _row(_rule("Mine", "matched-lengths"))})
    assert changes["rules"]["remove"] == ["Mine"]
    [warning] = [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]
    assert "rules etch did not create are kept" in warning and "Theirs" in warning and "Mine" not in warning
    assert "records no rule etch created" not in warning


def test_auth2_owned_row_of_another_kind_is_not_etchs():
    changes = _plan(_USER, {"schema": etch_board.SCHEMA, "rules": [_rule("Width", "width")]},
                    {"Mine": _row(_rule("Mine", "width"))})
    assert "rules" not in changes


def test_auth2_native_default_is_kept_even_when_owned():
    current = {**_USER, "rules": [_rule("Width", "width"), _rule("W2", "width")]}
    changes = _plan(current, {"schema": etch_board.SCHEMA, "rules": [_rule("W2", "width")]},
                    {"Width": _row(_rule("Width", "width"))})
    assert "rules" not in changes


def test_auth2_remove_rules_overrides_ownership():
    changes = _plan(_USER, {"schema": etch_board.SCHEMA, "rules": [_rule("Width", "width")],
                            "remove_rules": ["Theirs"]}, {})
    assert changes["rules"]["remove"] == ["Theirs"]


def test_auth2_old_state_without_rows_removes_nothing_and_says_why():
    changes = _plan(_USER, {"schema": etch_board.SCHEMA, "rules": [_rule("Width", "width")]}, {})
    assert "rules" not in changes
    [warning] = [line for line in changes["warnings"] if line.startswith("BOARD_RULE_KEPT_NATIVE")]
    assert "Mine" in warning and "Theirs" in warning and "records no rule etch created" in warning
