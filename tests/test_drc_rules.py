"""Rules-driven offline copper check: .RUL parsing, scope subset, priority, coverage (DRC-1, owner H183)."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import copper_check, drc_rules
from etch_for_altium.drc_rules import Unsupported, parse_scope

from test_copper_check import CLEAN_PADS, clean_nets, pad, tr, via, write


def rec(kind, name, s1="All", s2="All", enabled=True, priority=1, **values):
    vals = "".join(f"|{k}={v}" for k, v in values.items())
    return (f"|RULEKIND={kind}|SCOPE1EXPRESSION={s1}|SCOPE2EXPRESSION={s2}|NAME={name}"
            f"|ENABLED={'TRUE' if enabled else 'FALSE'}|PRIORITY={priority}{vals}")


BASE = [rec("Clearance", "Clearance", GAP="5.9055mil"), rec("HoleToHoleClearance", "H2H", GAP="10mil"),
        rec("MinimumSolderMaskSliver", "Sliver", MINSOLDERMASKWIDTH="10mil"),
        rec("ViasUnderSMD", "ViasUnderSMD", ALLOWED="FALSE"), rec("UnRoutedNet", "UnRoutedNet")]


def rul(tmp_path, *records, name="r.rul"):
    p = tmp_path / name
    p.write_bytes(("\r\n".join(records) + "\r\n").encode("latin-1"))
    return str(p)


def drc_reply(tmp_path, kinds):
    p = tmp_path / "drc.json"
    p.write_text(json.dumps({"result": {"options_census": {"batch_rule_kinds": kinds}}}))
    return str(p)


def run(tmp_path, nets, pads, records, **kw):
    cp, xp = write(tmp_path, nets, pads)
    return copper_check.check_files([cp], [xp], rules=rul(tmp_path, *records), **kw)


# ---------------------------------------------------------------- scope subset
def test_scope_subset_parses_and_matches():
    node = parse_scope("InNet('GND') Or (InNetClass('PWR') And IsVia)")
    assert drc_rules.matches(node, {"net": "GND", "kind": "track"})
    assert drc_rules.matches(node, {"net": "X", "kind": "via", "net_classes": ["PWR"]})
    assert not drc_rules.matches(node, {"net": "X", "kind": "pad", "net_classes": ["PWR"]})
    assert parse_scope("All") == ("all",)
    assert drc_rules.matches(parse_scope("OnLayer('Top Layer')"), {"layers": frozenset({"Top Layer"})})
    assert drc_rules.matches(parse_scope("InComponent('U1')"), {"component": "U1"})


def test_scope_outside_subset_names_the_construct_with_bare_mil():
    with pytest.raises(Unsupported, match=r"InRegion.*25\.4000mm"):
        parse_scope("InNet('GND') And InRegion(1000, 409.4488, 1322.8346, 732.2835)")
    for text in ("IsBGA", "CompPinCount < 5", "InDifferentialPair('USB')"):
        with pytest.raises(Unsupported):
            parse_scope(text)


def test_values_bare_numbers_are_mil():
    assert drc_rules.length_nm("5.9055mil") == 150_000
    assert drc_rules.length_nm("0.15mm") == 150_000
    assert drc_rules.length_nm("10") == 254_000


# ---------------------------------------------------------------- rule set
def test_highest_priority_matching_rule_wins(tmp_path):
    rs = drc_rules.load(rul(tmp_path, rec("Clearance", "Wide", "InNet('A')", priority=1, GAP="0.5mm"),
                            rec("Clearance", "Board", priority=2, GAP="0.1mm")))
    a, b, c = ({"net": n, "kind": "track"} for n in ("A", "B", "C"))
    assert rs.pick("Clearance", a, b).name == "Wide"
    assert rs.pick("Clearance", b, a).name == "Wide"  # either order, as Altium
    assert rs.pick("Clearance", b, c).name == "Board"


def test_width_and_short_circuit_are_native_only_class_not_implemented(tmp_path):
    rs = drc_rules.load(rul(tmp_path, *BASE, rec("Width", "W", MINLIMIT="8mil"), rec("ShortCircuit", "S", ALLOWED="FALSE")))
    reasons = {r["rule"]: r["reason"] for r in rs.coverage()["native_only"]}
    assert reasons == {"W": "class not implemented", "S": "class not implemented"}


def test_coverage_batch_state_unknown_without_drc_options(tmp_path):
    cov = drc_rules.load(rul(tmp_path, *BASE)).coverage()
    assert cov["batch_state"] == "unknown" and "native batch state unknown" in cov["summary"]
    cov = drc_rules.load(rul(tmp_path, *BASE), {"options_census": {"batch_rule_kinds": [0, 15, 16, 52, 53]}}).coverage()
    assert cov["batch_state"] == "known" and cov["batch_off_rules"] == ["ViasUnderSMD"]
    assert "ViasUnderSMD" not in cov["checked_classes"] and "1 rules off in the native batch DRC" in cov["summary"]


def test_bad_rules_file_refused(tmp_path):
    bad = tmp_path / "bad.rul"; bad.write_text("not a rules file\n")
    with pytest.raises(drc_rules.RulesError):
        drc_rules.load(str(bad))


# ---------------------------------------------------------------- checker driven by rules
def test_clearance_limit_comes_from_the_rule(tmp_path):
    nets = {"A": [tr((0, 0), (5, 0))], "B": [tr((0, 0.7), (5, 0.7))]}  # pad/track 0.3 mm, track/track 0.5 mm
    pads = [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 0, 0.7), pad("B2", "B", 5, 0.7)]
    assert "Clearance" not in run(tmp_path, nets, pads, BASE)["counts"]  # 0.15 mm rule
    tight = [rec("Clearance", "Wide", "InNet('B')", GAP="0.4mm")] + BASE
    v = run(tmp_path, nets, pads, tight, out=str(tmp_path / "all.json"))
    assert v["counts"]["Clearance"] >= 1
    rows = json.loads((tmp_path / "all.json").read_text())["rows"]
    assert {r["required_mm"] for r in rows if r["class"] == "Clearance"} == {0.4}
    assert {r["rule"] for r in rows if r["class"] == "Clearance"} == {"Wide"}


def test_disabled_rule_gives_no_rows(tmp_path):
    nets = {"A": [tr((0, 0), (5, 0))], "B": [tr((0, 0.2), (5, 0.2))]}
    pads = [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 0, 0.2), pad("B2", "B", 5, 0.2)]
    off = [rec("Clearance", "Clearance", enabled=False, GAP="0.15mm")] + BASE[1:]
    v = run(tmp_path, nets, pads, off)
    assert "Clearance" not in v["counts"] and v["coverage"]["disabled_rules"] == ["Clearance"]
    assert "Clearance" not in v["coverage"]["checked_classes"]


def test_via_under_smd_follows_rule_and_batch_state(tmp_path):
    nets = {"A": [tr((0, 0), (5, 0)), via(0, 0)], "B": [tr((0, 2), (5, 2))]}
    v = run(tmp_path, nets, CLEAN_PADS, BASE)
    assert v["counts"]["ViasUnderSMD"] == 1
    allowed = BASE[:3] + [rec("ViasUnderSMD", "ViasUnderSMD", ALLOWED="TRUE")] + BASE[4:]
    assert "ViasUnderSMD" not in run(tmp_path, nets, CLEAN_PADS, allowed)["counts"]
    v = run(tmp_path, nets, CLEAN_PADS, BASE, drc_options=drc_reply(tmp_path, [0, 15, 16, 52, 53]))
    assert "ViasUnderSMD" not in v["counts"] and v["coverage"]["batch_off_rules"] == ["ViasUnderSMD"]


def test_unrouted_only_for_nets_a_rule_matches(tmp_path):
    nets = {"A": [tr((0, 0), (2, 0))], "B": [tr((0, 2), (5, 2))]}  # A stops short of A2
    assert run(tmp_path, nets, CLEAN_PADS, BASE)["counts"].get("UnRoutedNet") == 1
    only_b = BASE[:4] + [rec("UnRoutedNet", "UnRoutedNet", "InNet('B')")]
    assert "UnRoutedNet" not in run(tmp_path, nets, CLEAN_PADS, only_b)["counts"]


def test_no_rules_file_keeps_flags_and_reports_defaults_coverage(tmp_path):
    cp, xp = write(tmp_path, clean_nets(), CLEAN_PADS)
    v = copper_check.check_files([cp], [xp], clearance="0.2mm")
    assert v["coverage"]["source"] == "defaults" and v["rules_mm"]["clearance_default"] == 0.2


def test_rules_and_length_flags_conflict(tmp_path):
    with pytest.raises(copper_check.CopperCheckError, match="--rules"):
        run(tmp_path, clean_nets(), CLEAN_PADS, BASE, clearance="0.2mm")
    cp, xp = write(tmp_path, clean_nets(), CLEAN_PADS)
    with pytest.raises(copper_check.CopperCheckError, match="--drc-options"):
        copper_check.check_files([cp], [xp], drc_options=drc_reply(tmp_path, [0]))
