"""IR-3 board header: typed resources, refusals, canonical form, Bench1 header vs the applied board header."""
from __future__ import annotations

import json
from pathlib import Path

import pytest

from etch_for_altium.design import (Copper, DesignError, Dielectric, DiffPair, Hole, NetClass, Outline, Rule,
                                    Stackup, canonical_bytes, compare_applied, compile_file)
from etch_for_altium.design import header
from etch_for_altium.design.header import compile_header

ROOT = Path(__file__).resolve().parents[1]
BENCH1 = ROOT / "examples" / "test-boards" / "bench1"


def _header(**items):
    return compile_header(type("B", (), dict(items))())


def _code(fn) -> str:
    with pytest.raises(DesignError) as e:
        fn()
    return e.value.code


def test_unit_missing_late_invalid():
    assert _code(lambda: _header(outline=Outline.rect("1mm", "1mm"))) == "HEADER_UNIT_MISSING"
    assert _code(lambda: _header(outline=Outline.rect("1mm", "1mm"), unit="mm")) == "HEADER_UNIT_LATE"
    assert _code(lambda: _header(unit="inch")) == "HEADER_UNIT_INVALID"
    assert _header() is None


def test_item_and_rule_kind_refusals():
    assert _code(lambda: Rule("X", "teleport")) == "HEADER_RULE_KIND_UNKNOWN"
    assert _code(lambda: Outline("0mm", "0mm", "1mm", "0mm")) == "HEADER_ITEM_INVALID"
    assert _code(lambda: Stackup(Dielectric("0.2mm", er="4.4", loss_tangent="0", type="core"))) == "HEADER_ITEM_INVALID"
    assert _code(lambda: Stackup(Copper("Top", "35um"), Dielectric("1mm", er="4.4", loss_tangent="0", type="core"),
                                 Copper("Bottom", "35um"), Dielectric("12.6mil", er="4.8", loss_tangent="0", type="core"))) == "HEADER_ITEM_INVALID"
    assert _code(lambda: DiffPair("P", "A", "A")) == "HEADER_ITEM_INVALID"
    assert _code(lambda: NetClass("C")) == "HEADER_ITEM_INVALID"
    assert _code(lambda: _header(unit="mm", rules=[Rule("A", "clearance"), Rule("A", "clearance")])) == \
        "HEADER_ITEM_INVALID"
    assert _code(lambda: _header(unit="mm", outline="40x30")) == "HEADER_ITEM_INVALID"


def test_lengths_need_units_and_no_floats():
    assert _code(lambda: Rule("C", "clearance", gap="0.15")) == "BARE_LENGTH"
    assert _code(lambda: Rule("C", "clearance", gap=0.15)) == "FLOAT_QUANTITY"
    assert _code(lambda: Rule("C", "clearance", gap="0.15mm", foo=1.0)) == "FLOAT_QUANTITY"
    assert _code(lambda: Dielectric("0.2mm", er=4.4, loss_tangent="0", type="core")) == "FLOAT_QUANTITY"
    assert _code(lambda: _header(unit="mm", rules=[Rule("W", "width", scope1="InRegion(1, 2mm, 3mm, 4mm)")])) == \
        "BARE_LENGTH"


def test_gap_kinds_compile_and_are_listed_up_front(monkeypatch):
    # B14 closed: board-outline-clearance is writable (no gap); the gap mechanism stays for future kinds.
    ir = _header(unit="mil", rules=[Rule("BOC", "board-outline-clearance", gap="10mil")])
    assert ir["gaps"] == []
    assert ir["rules"][0]["altium_kind"] == "eRule_BoardOutlineClearance"
    assert ir["rules"][0]["constraints"] == {"gap_nm": 254000}
    monkeypatch.setitem(header.RULE_KINDS_NO_WRITE, "board-outline-clearance", ("B14", "eRule_BoardOutlineClearance"))
    ir = _header(unit="mil", rules=[Rule("BOC", "board-outline-clearance", gap="10mil")])
    assert ir["gaps"] == [{"address": "header.rules.BOC", "kind": "board-outline-clearance", "reason":
                           "no pcb.rules.apply write path (RULE_KIND_UNSUPPORTED)", "register": "B14"}]


def test_canonical_form_is_stable_and_sorted():
    def make(order):
        rules = [Rule("Z", "clearance", gap="1mil"), Rule("A", "width", min="0.2mm", max="1mm")]
        holes = [Hole(("3mm", "3mm"), "3.2mm"), Hole(("1mm", "1mm"), "3.2mm", plated=True)]
        return _header(unit="mm", outline=Outline.rect("40mm", "30mm"), holes=holes[::order],
                       stackup=Stackup(Copper("Top", "35um"), Dielectric("1.5mm", er="4.4", loss_tangent="0", type="core"), Copper("Bottom", "35um")),
                       rules=rules[::order], diff_pairs=[DiffPair("D", "D_P", "D_N")])
    a, b = make(1), make(-1)
    assert canonical_bytes(a) == canonical_bytes(b)
    assert [r["name"] for r in a["rules"]] == ["A", "Z"] and a["holes"][0]["at_nm"] == [1000000, 1000000]
    assert a["outline"]["vertices_nm"][2] == [40000000, 30000000]
    assert a["stackup"]["layers"][0]["dielectric"] == {"dielectric_constant_ppm": 4400000, "height_nm": 1500000,
                                                       "loss_tangent_ppm": 0, "type": "core", "material": "FR-4"}
    assert a["rules"][1]["constraints"] == {"gap_nm": 25400} and a["rules"][1]["altium_kind"] == "eRule_Clearance"
    assert all(isinstance(v, int) for v in a["rules"][0]["constraints"].values())


def test_bench1_header_matches_applied_board_header():
    ir = compile_file(str(BENCH1 / "bench1.py"))
    assert ir["header"]["unit"] == "mm" and ir["header"]["gaps"] == []
    applied = _renumbered(json.loads((BENCH1 / "applied-header.json").read_text()))
    table = compare_applied(ir["header"], applied)
    status = {item: s for item, s, _ in table["rows"]}
    assert table["counts"] == {"equal": 15, "differs (B21)": 2, "ignored": 1}
    assert status["rules.Width_U1_GND"] == status["rules.PlaneConnect_U1_EP"] == "differs (B21)"
    assert status["stackup.Bottom Layer.dielectric"] == "ignored"
    assert len(table["undeclared_rules"]) == 36 and "LIVEB26_W" in table["undeclared_rules"]


def test_compare_reports_real_differences():
    ir = compile_file(str(BENCH1 / "bench1.py"))
    applied = _renumbered(json.loads((BENCH1 / "applied-header.json").read_text()))
    for r in applied["rules"]:
        if r["name"] == "Clearance":
            r["constraints"]["gap_nm"] = 152400
        if r["name"] == "Width_U1_GND":
            r["scope1"] = "InNet('GND')"
    applied["stackup"][1]["copper_thickness_nm"] = 35001
    status = {item: (s, d) for item, s, d in compare_applied(ir["header"], applied)["rows"]}
    assert status["rules.Clearance"] == ("differs", "gap_nm")
    assert status["rules.Width_U1_GND"] == ("differs", "scope1")
    assert status["stackup.GND1"] == ("differs", "copper_thickness_nm")


def _renumbered(applied: dict) -> dict:
    """The BENCH1 readback numbered Width 4/3/2 next to other board width rules (LIVEB26_W); the source now numbers
    its 3 Width rules 3/2/1 (BOARD-PLAN-CHECK1: etch board apply removes the other rules of the kind)."""
    for r in applied["rules"]:
        if r["name"] in ("Width", "WidthPower", "Width_U1_GND"):
            r["priority"] -= 1
    return applied
