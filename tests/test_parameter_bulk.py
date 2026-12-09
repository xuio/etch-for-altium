"""bom.plan bulk rules (Parameter Manager equivalent): match, merge, rename/set/remove diff, conflicts, no-op re-plan."""
from __future__ import annotations

from providerdata_cli import run_json

SHEETS = {"power": r"C:\w\Power.SchDoc", "mcu": r"C:\w\MCU.SchDoc"}


def comp(uid, designator, lib, sheet="power", **params):
    return {"source_path": SHEETS[sheet], "unique_id": uid, "designator": designator, "library_reference": lib, "parameters": params}


PARTS = [
    comp("A1", "R1", "RES_0603", Value="10k", Tolerance="1%", Old="x"),
    comp("A2", "R2", "RES_0603", Value="4k7", Tol="1%"),
    comp("A3", "C1", "CAP_0402", Value="100n"),
    comp("B1", "R10", "RES_0603", "mcu", Value="1k"),
    comp("B2", "U1", "STM32", "mcu", Value="MCU"),
]


def run(rules, components=PARTS):
    return run_json("parameter-bulk", {"rules": rules, "components": components})


def rows(result):
    return {e["designator"]: [(r["op"], r["parameter"], r["old"], r["new"]) for r in e["rows"]] for e in result["edits"]}


def test_filters_by_library_reference_designator_and_sheet():
    out = run([{"match": {"library_reference": "res_*", "sheet": "Power.SchDoc"}, "set": {"Power": "0.1W"}}])
    assert sorted(rows(out)) == ["R1", "R2"]
    out = run([{"match": {"designator": "R1?|U*"}, "set": {"Power": "x"}}])
    assert sorted(rows(out)) == ["R10", "U1"]


def test_changed_rows_only_add_edit_rename_remove():
    out = run([{"match": {"library_reference": "RES_0603"}, "rename": {"Tol": "Tolerance"}, "set": {"Value": "10k", "Power": "0.1W"}, "remove": ["Old"]}])
    got = rows(out)
    assert got["R1"] == [("add", "Power", None, "0.1W"), ("remove", "Old", "x", None)]
    assert got["R2"] == [("rename", "Tol", "Tol", "Tolerance"), ("add", "Power", None, "0.1W"), ("edit", "Value", "4k7", "10k")]
    assert sorted(got) == ["R1", "R10", "R2"]


def test_replan_of_applied_state_is_a_no_op():
    applied = [comp("A2", "R2", "RES_0603", Value="10k", Tolerance="1%", Power="0.1W")]
    out = run([{"rename": {"Tol": "Tolerance"}, "set": {"Value": "10k", "Power": "0.1W"}}], applied)
    assert out["edits"][0]["changed"] is False and out["edits"][0]["rows"] == []


def test_present_empty_parameter_reads_as_empty_string_not_absent():
    # Altium returns null text for an empty parameter; it is present ("") and must not look like an absent one (None).
    parts = [comp("A9", "C9", "CAP_0402", Value="1u", Supplier=None)]
    got = rows(run([{"set": {"Supplier": "Digi-Key", "Vendor": "x"}}], parts))
    assert got["C9"] == [("edit", "Supplier", "", "Digi-Key"), ("add", "Vendor", None, "x")]
    assert run([{"set": {"Supplier": ""}}], parts)["edits"][0]["rows"] == []
    assert rows(run([{"remove": ["Supplier"]}], parts))["C9"] == [("remove", "Supplier", "", None)]


def test_later_rule_overrides_earlier_and_names_are_case_insensitive():
    out = run([{"set": {"value": "A"}}, {"match": {"designator": "R1"}, "set": {"VALUE": "B"}}])
    assert rows(out)["R1"] == [("edit", "Value", "10k", "B")]


def test_rename_onto_existing_name_is_a_conflict():
    out = run([{"match": {"designator": "R1"}, "rename": {"Value": "Tolerance"}}])
    assert out["code"] == "PARAMETER_RENAME_TARGET_EXISTS"


def test_invalid_rules_fail_fast():
    assert run([{"set": {"A": "1"}, "remove": ["a"]}])["code"] == "BOM_PARAMETER_SET_REMOVE_CONFLICT"
    assert run([{"match": {"footprint": "x"}, "set": {"A": "1"}}])["code"] == "UNKNOWN_FIELDS"
    assert run([{"match": {"designator": "R*"}}])["code"] == "BULK_RULE_EMPTY"
    assert run([])["code"] == "BULK_RULES_INVALID"
    assert run([{"rename": {"A": "C", "B": "c"}}])["code"] == "PARAMETER_RENAME_TARGET_DUPLICATE"
    assert run([{"rename": {"Tol": "Tolerance"}, "remove": ["Tolerance"]}])["code"] == "PARAMETER_RENAME_REMOVE_CONFLICT"
