"""CLSCTX1: net classes into the offline copper check; PRIOOPEN1: an unresolved rule never silences pairs it may judge.

Native semantics (CALIB11 A/B, CALIB12 B2): the highest-priority matching Clearance rule judges a pair."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import copper_check
from test_copper_check import tr, write
from test_drc_rules import rec, rul

# LED pair (class LED) and USB pair (no class), both 0.15 mm apart (track 0.2 mm, centres 0.35 mm)
NETS = {"LED_G": [tr((0, 0), (5, 0))], "LED_R": [tr((0, 0.35), (5, 0.35))],
        "USB_P": [tr((0, 10), (5, 10))], "USB_N": [tr((0, 10.35), (5, 10.35))]}
CLASS = "InNetClass('LED')"


def classes_file(tmp_path, value):
    p = tmp_path / "classes.json"
    p.write_text(json.dumps(value))
    return str(p)


def run(tmp_path, records, classes=None, context_classes=None):
    cp, xp = write(tmp_path, NETS, [])
    if context_classes is not None:  # the class block inside the context reply itself
        ctx = json.loads(open(xp).read())
        ctx["net_classes"] = context_classes
        open(xp, "w").write(json.dumps(ctx))
    out = tmp_path / "all.json"
    kw = {"net_classes": classes_file(tmp_path, classes)} if classes is not None else {}
    v = copper_check.check_files([cp], [xp], rules=rul(tmp_path, *records), out=str(out), **kw)
    full = json.loads(out.read_text())
    rows = [r for r in full["rows"] if r["class"] == "Clearance"]
    return v, rows, (full.get("undecided") or {}).get("rows", [])


def pairs(rows):
    return sorted(tuple(r["nets"]) for r in rows)


LED = {"net_classes": {"LED": ["LED_G", "LED_R"]}}
A = [rec("Clearance", "CLS_A", CLASS, CLASS, priority=1, GAP="0.17mm"), rec("Clearance", "Default", priority=2, GAP="0.15mm")]
B = [rec("Clearance", "CLS_B", CLASS, CLASS, priority=1, GAP="0.10mm"), rec("Clearance", "Default", priority=2, GAP="0.151mm")]
B2 = [rec("Clearance", "Default", priority=1, GAP="0.151mm"), rec("Clearance", "CLS_B", CLASS, CLASS, priority=2, GAP="0.10mm")]


def test_class_rule_gives_the_row_with_classes(tmp_path):  # CALIB11 A: native 1 row, LED pair by the class rule
    v, rows, und = run(tmp_path, A, LED)
    assert pairs(rows) == [("LED_G", "LED_R")] and {r["rule"] for r in rows} == {"CLS_A"}
    assert rows[0]["required_mm"] == 0.17 and und == [] and v["ok"] is False
    assert all(n["rule"] != "CLS_A" for n in v["coverage"]["native_only"])
    assert "net_classes" in v["inputs"]


def test_more_lenient_class_rule_wins_for_its_pair(tmp_path):  # CALIB11 B: LED pair no row, USB pair by default
    v, rows, und = run(tmp_path, B, LED)
    assert pairs(rows) == [("USB_N", "USB_P")] and {r["rule"] for r in rows} == {"Default"} and und == []


def test_priority_swap_default_wins_for_both_pairs(tmp_path):  # CALIB12 B2: both pairs by the default rule
    for classes in (LED, None):  # lower-priority unknown class: no effect, nothing undecided
        _, rows, und = run(tmp_path, B2, classes)
        assert pairs(rows) == [("LED_G", "LED_R"), ("USB_N", "USB_P")] and und == []


def test_unknown_class_higher_priority_gives_undecided_not_silence(tmp_path):  # PRIOOPEN1 (CALIB11 Flag 2)
    v, rows, und = run(tmp_path, B)
    assert rows == [] and v["ok"] is False and v["undecided"]["count"] == 2
    usb = next(r for r in und if r["nets"] == ["USB_N", "USB_P"])
    assert usb["unresolved_rule"] == "CLS_B" and usb["rule"] == "Default" and usb["required_mm"] == 0.151
    assert "LED" in usb["unresolved_reason"]


def test_stricter_unknown_class_rule_makes_pairs_undecided(tmp_path):  # A without classes: was silently clean
    v, rows, und = run(tmp_path, A)
    assert rows == [] and v["ok"] is False and len(und) == 2
    assert {r["unresolved_required_mm"] for r in und} == {0.17}


def test_unknown_class_rule_scoped_out_by_a_decidable_term_does_not_block(tmp_path):
    scoped = f"{CLASS} And InNet('LED_G')"
    records = [rec("Clearance", "CLS_X", scoped, CLASS, priority=1, GAP="0.10mm"),
               rec("Clearance", "Default", priority=2, GAP="0.151mm")]
    _, rows, und = run(tmp_path, records)
    assert pairs(rows) == [("USB_N", "USB_P")]  # the USB pair cannot match CLS_X: judged by Default
    assert pairs(und) == [("LED_G", "LED_R")]


def test_class_members_from_the_context_reply(tmp_path):
    table = {"columns": ["class", "nets"], "rows": [["LED", ["LED_G", "LED_R"]]]}
    _, rows, und = run(tmp_path, B, context_classes=table)
    assert pairs(rows) == [("USB_N", "USB_P")] and und == []


def test_net_classes_of_reads_pull_reply_and_envelopes():
    pull = {"status": "succeeded", "result": {"classes": [
        {"name": "LED", "class_kind": "net", "members": ["LED_G", "LED_R"]},
        {"name": "All Nets", "class_kind": "net", "members": [], "generated": True},
        {"name": "PARTS", "class_kind": "component", "members": ["U1"]}]}}
    assert copper_check.net_classes_of([pull]) == {"LED": ["LED_G", "LED_R"]}
    rows = {"net_classes": [{"name": "PWR", "members": ["V5"]}]}
    assert copper_check.net_classes_of([rows, {"net_classes": {"PWR": ["V3", "V5"]}}]) == {"PWR": ["V5", "V3"]}


def test_net_classes_input_checks(tmp_path):
    cp, xp = write(tmp_path, NETS, [])
    with pytest.raises(copper_check.CopperCheckError, match="needs --rules"):
        copper_check.check_files([cp], [xp], net_classes=classes_file(tmp_path, LED))
    with pytest.raises(copper_check.CopperCheckError, match="no net class"):
        copper_check.check_files([cp], [xp], rules=rul(tmp_path, *B), net_classes=classes_file(tmp_path, {"x": 1}))


# CLSNATIVE1: pcb.routing.context carries the board's user net classes natively as {"net_classes": {CLASS: [NETS]}}
# (class objects of net kind, Altium's "All Nets" superclass skipped); no class file needed.
NATIVE = {"LED": ["LED_G", "LED_R"], "PWR": ["V3", "V5"]}


def test_native_context_classes_calib11_a_one_row_without_class_file(tmp_path):
    v, rows, und = run(tmp_path, A, context_classes=NATIVE)
    assert pairs(rows) == [("LED_G", "LED_R")] and und == [] and "net_classes" not in v.get("inputs", {})


def test_native_context_classes_calib11_b_one_row_without_class_file(tmp_path):
    _, rows, und = run(tmp_path, B, context_classes=NATIVE)
    assert pairs(rows) == [("USB_N", "USB_P")] and und == []


def test_rule_class_absent_from_native_context_stays_undecided(tmp_path):
    v, rows, und = run(tmp_path, A, context_classes={"PWR": ["V3", "V5"]})
    assert rows == [] and und and v["ok"] is False


def test_class_file_overrides_the_context_class(tmp_path):  # precedence: --net-classes replaces the class it names
    moved = {"net_classes": {"LED": ["USB_N", "USB_P"]}}
    _, rows, und = run(tmp_path, A, classes=moved, context_classes=NATIVE)
    assert pairs(rows) == [("USB_N", "USB_P")] and und == []


def test_empty_class_file_error_names_no_internal_action(tmp_path):
    cp, xp = write(tmp_path, NETS, [])
    with pytest.raises(copper_check.CopperCheckError) as err:
        copper_check.check_files([cp], [xp], rules=rul(tmp_path, *B), net_classes=classes_file(tmp_path, {"x": 1}))
    assert "design.pcb.pull" not in str(err.value) and "etch pull" in str(err.value)
