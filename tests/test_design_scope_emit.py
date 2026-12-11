"""SCOPE-EMIT1: board.json is etch INPUT, so the board-setup emitter writes rule scopes in the IR's unit-suffixed
form (what pcb.rules.apply requires, H170); the writer converts to Altium's stored bare mil (H171). Compares between a
pulled board (bare mil) and the source (units) normalize both sides."""
from __future__ import annotations

import pytest

from etch_for_altium import etch_board
from etch_for_altium.design import DesignError, Rule, compare_applied
from etch_for_altium.design.compiler import board_setup
from etch_for_altium.design.header import compile_header
from providerdata_cli import run_json

REGION = "IsVia And InNet('GND') And InRegion(26.7mm, 11.7mm, 32.3mm, 17.3mm)"
STORED = "IsVia And InNet('GND') And InRegion(1051.1811, 460.6299, 1271.6535, 681.1024)"


def _header(*rules, unit="mm"):
    return compile_header(type("B", (), {"unit": unit, "rules": list(rules)})())


def _emitted(*rules, unit="mm"):
    return board_setup({"board": "B", "header": _header(*rules, unit=unit)})["rules"]


def _pulled(rows):
    """What `etch board pull` reads back after the writer stored the rules (scopes in bare mil)."""
    return {"rules": [dict(row, kind=etch_board.rule_kind(row["kind"]),
                           scope1=STORED if row["scope1"] == REGION else row["scope1"]) for row in rows]}


def test_emitted_scope_keeps_units_and_passes_the_writer_check():
    rows = _emitted(Rule("PlaneConnect", "plane-connect", scope1=REGION),
                    Rule("Both", "clearance", scope1="InRegion(1in, 2mm, 3um, 4mil)", scope2="InNet('GND')", gap="0.2mm"))
    by = {r["name"]: r for r in rows}
    assert by["PlaneConnect"]["scope1"] == REGION and by["PlaneConnect"]["scope2"] == "All"
    assert by["Both"]["scope1"] == "InRegion(1in, 2mm, 3um, 4mil)"
    plan = etch_board.plan({"rules": []}, {"schema": etch_board.SCHEMA, "version": "1.0.0", "rules": rows})
    sent = [(r["scope1"], r["scope2"]) for r in plan["rules"]["write"]]
    assert (REGION, "All") in sent
    for unit in ("mm", "mil"):
        checked = _normalize_cs([s for pair in sent for s in pair], unit)
        assert [row["failure"] for row in checked] == [None] * len(checked), checked
    assert _normalize_cs([STORED], "mm")[0]["failure"]["code"] == "RULE_SCOPE_UNIT_REQUIRED"


def _normalize_cs(scopes, unit):
    return run_json("pcb-rule-scope-normalize", [{"scope": s, "board_unit": unit} for s in scopes])


def test_scope_without_altium_encoding_is_a_design_error_with_its_source_line():
    with pytest.raises(DesignError) as caught:
        _header(Rule("Odd", "width", scope1="InRegion(1mm, 2mm, 3mm, 4mm) And Foo(0.0000001mm)"))
    assert caught.value.code == "RULE_SCOPE_INVALID"
    (finding,) = caught.value.findings
    assert finding["code"] == "RULE_SCOPE_INVALID" and finding["source"].endswith(f"{__file__.rsplit('/', 1)[-1]}:"
                                                                                  f"{_line_of('Foo(0.0000001mm)')}")


def test_emitter_still_refuses_a_scope_without_altium_encoding():
    header = _header(Rule("W", "width", scope1="InNet('A')"))
    header["rules"][0]["scope1"] = "InRegion(1mm, 2mm, 3mm, 4mm) And Foo(0.0000001mm)"
    with pytest.raises(DesignError) as caught:
        board_setup({"board": "B", "header": header})
    assert caught.value.code == "RULE_SCOPE_INVALID" and "header.rules.W" in str(caught.value)


def _line_of(text: str) -> int:
    with open(__file__, encoding="utf-8") as handle:
        return next(n for n, line in enumerate(handle, 1) if text in line and "Rule(" in line)


def test_pull_vs_source_treats_bare_mil_and_units_as_one_region():
    rows = _emitted(Rule("PlaneConnect", "plane-connect", scope1=REGION))
    desired = {"schema": etch_board.SCHEMA, "version": "1.0.0", "rules": rows}
    assert "rules" not in etch_board.plan(_pulled(rows), desired)
    writer = dict(rows[0], kind=etch_board.rule_kind(rows[0]["kind"]))
    assert etch_board.same(_pulled(rows)["rules"][0], writer)
    shifted = [dict(rows[0], scope1=REGION.replace("26.7mm", "26.71mm"))]
    plan = etch_board.plan(_pulled(rows), dict(desired, rules=shifted))
    assert [r["name"] for r in plan["rules"]["write"]] == ["PlaneConnect"]
    assert not etch_board.same(_pulled(rows)["rules"][0], dict(writer, scope1=shifted[0]["scope1"]))


def test_header_compare_applied_normalizes_both_sides():
    header = _header(Rule("PlaneConnect", "plane-connect", scope1=REGION))
    rule = header["rules"][0]
    applied = {"rules": [{"name": "PlaneConnect", "rule_kind": rule["altium_kind"], "scope1": STORED, "scope2": "All",
                          "priority": rule["priority"], "enabled": rule["enabled"],
                          "constraints": dict(rule["constraints"])}]}

    def row():
        (found,) = [r for r in compare_applied(header, applied)["rows"] if "PlaneConnect" in r[0]]
        return found

    assert row()[1] == "equal", row()
    applied["rules"][0]["scope1"] = STORED.replace("1051.1811", "1051.5748")  # +0.01 mm
    assert row()[1] == "differs" and "scope1" in row()[2], row()
