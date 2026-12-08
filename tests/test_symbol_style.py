"""Symbols by construction (symbol_style) and the executable style lint (symbol_lint)."""

import json
from pathlib import Path

import pytest

from etch_for_altium.managed_symbol import managed_symbol_request, symbol_ir_to_managed_operation
from etch_for_altium.symbol_lint import lint_bundle, lint_managed_operations
from etch_for_altium.symbol_style import (Group, Part, Pin, SymbolStyleError, boxed, glyph, to_bundle_resource)

ROOT = Path(__file__).resolve().parents[1]
GOLDEN = sorted((ROOT / "fixtures/library-ir/symbols").glob("*.json"))


def _bundle(*symbols):
    return {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": "SchLib",
            "library_name": "T", "resources": [to_bundle_resource(item) for item in symbols]}


def _ldo():
    return boxed("LDO", "U", [Part("LDO", [
        Group("in", [Pin("1", "VIN", "supply")]), Group("ctl", [Pin("3", "EN", "input")]),
        Group("gnd", [Pin("2", "GND", "ground")]), Group("out", [Pin("5", "VOUT", "output", electrical="power")])])])


def test_boxed_layout_follows_the_rules_by_construction():
    pins = {p["name"]: p for p in _ldo()["parts"][0]["pins"]}
    body = _ldo()["parts"][0]["body"]
    assert pins["VIN"]["side"] == pins["EN"]["side"] == pins["GND"]["side"] == "left"
    assert pins["VOUT"]["side"] == "right"
    assert pins["VIN"]["at"][1] == -100 and pins["GND"]["at"][1] == body[1] + 100  # supply top, ground bottom row
    assert pins["VIN"]["at"][1] - pins["EN"]["at"][1] == 200  # one empty row between groups
    assert all(p["length"] == 200 and p["at"][0] in (body[0], body[2]) for p in pins.values())
    assert pins["VIN"]["orientation"] == 180 and pins["VOUT"]["orientation"] == 0  # body end + outward (F15)
    assert all(v % 100 == 0 for v in body)


def test_generated_symbols_lint_clean():
    report = lint_bundle(_bundle(_ldo(), *(glyph(kind, kind.upper(), "X") for kind in
                                           ("resistor", "capacitor", "capacitor-polarized", "diode", "led", "testpoint"))))
    assert report["errors"] == 0, report["findings"]


def test_demo_library_is_lint_clean():
    report = lint_bundle(json.loads((ROOT / "examples/demo-usb-ldo/EtchDemo.desired.json").read_text()))
    assert report["symbols"] == 9 and report["errors"] == 0, report["findings"]


@pytest.mark.parametrize("path", GOLDEN, ids=lambda p: p.stem)
def test_golden_symbols_lint_clean_as_managed_requests(path):
    report = lint_managed_operations([symbol_ir_to_managed_operation(json.loads(path.read_text()))])
    assert report["errors"] == 0, report["findings"]


@pytest.mark.parametrize("spec, message", [
    (lambda: boxed("X", "U", [Part("P", [Group("rails", [Pin("1", "VCC", "supply"), Pin("2", "GND", "ground")])])]), "distinct rails"),
    (lambda: boxed("X", "J", [Part("P", [Group("g", [Pin("1", "A", "passive")])])], kind="connector"), "declares the edge"),
    (lambda: boxed("X", "U", [Part("P", [Group("g", [Pin("1", "RESET_N", "input")])])]), "active_low"),
    (lambda: boxed("X", "U", [Part("P", [Group("g", [Pin("1", "A", "input")], side="top")])]), "no top or bottom"),
    (lambda: boxed("X", "U", [Part("P", [Group("g", [Pin(str(i), "SIGNAL_NAME_THAT_IS_VERY_LONG_" + str(i), "input")
                                                     for i in range(2)]), Group("o", [Pin("9", "X" * 40, "output")])])]), "wide"),
    (lambda: glyph("inductor-unknown", "L", "L"), "unknown glyph"),
])
def test_wrong_input_is_refused(spec, message):
    with pytest.raises(SymbolStyleError, match=message):
        spec()


def test_lint_reports_the_known_defects_of_hand_drawn_symbols():
    bad = to_bundle_resource(_ldo())
    for item in bad["spec"]["primitives"]:
        if item["kind"] == "pin" and item["name"] == "GND":  # a bottom-edge ground pin
            item.update(at=["0mil", "-500mil"], orientation="270 Degrees")
        if item["kind"] == "designator":
            item.update(autoposition=False)  # the default profile auto-positions designators
    rules = {f["rule"] for f in lint_bundle({**_bundle(), "resources": [bad]})["findings"]}
    assert {"L-SIDE", "L-DESIGNATOR"} <= rules


def test_managed_pins_anchor_on_the_body_and_point_outward():
    # F15: Location at the body end, orientation outward (left 180 = 2, right 0 = 0).
    document = json.loads((ROOT / "fixtures/library-ir/symbols/u-qfn-golden.json").read_text())
    pins = {p["designator"]: p for p in symbol_ir_to_managed_operation(document)["primitives"] if p["kind"] == "pin"}
    for source in document["pins"]:
        pin = pins[str(source["designator"])]
        assert pin["at_internal"] == [v * 10_000 for v in source["at_mil"]]
        assert pin["orientation"] == (2 if source["side"] == "left" else 0)


def test_managed_request_matches_altium_readback_forms():
    # F14: no empty pin description (read back as null), navy parameter colour, hidden metadata,
    # glyph pin text hidden, designator/comment at a fixed anchor.
    document = json.loads((ROOT / "fixtures/library-ir/symbols/r-golden.json").read_text())
    operation = symbol_ir_to_managed_operation(document)
    pins = [p for p in operation["primitives"] if p["kind"] == "pin"]
    params = [p for p in operation["primitives"] if p["kind"] == "parameter" and p["name"] != "Comment"]
    assert pins and all(p.get("description", "x") != "" and not p["show_name"] and not p["show_designator"] for p in pins)
    assert params and all(p["color"] == 0x800000 and p["hidden"] for p in params)
    texts = [p for p in operation["primitives"] if p["kind"] == "designator" or p.get("name") == "Comment"]
    assert len(texts) == 2 and all(p["autoposition"] is True and "at_internal" in p for p in texts)


def test_managed_request_refuses_a_symbol_that_breaks_the_rules():
    document = json.loads((ROOT / "fixtures/library-ir/symbols/u-qfn-golden.json").read_text())
    document["graphics"][0]["bounds_mil"][2] += 1000
    document["parts"][0]["body_bounds_mil"][2] += 1000
    for pin in document["pins"]:
        if pin["side"] == "right": pin["at_mil"][0] += 1000
    from etch_for_altium.library_ir import content_hash
    document["content_hash"] = content_hash(document)
    with pytest.raises(ValueError, match="L-BODY"):
        managed_symbol_request("x.SchLib", "0" * 64, [document])


def test_io_pin_numbers_clear_the_direction_marker():
    from etch_for_altium.symbol_style import Group, Part, Pin, Rules, boxed, to_bundle_resource
    margin = Rules().io_number_margin
    assert margin == 130  # profile symbol.pin_numbers.io_side_margin_mil
    symbol = boxed("IO_DEMO", "U", [Part("IO", [
        Group("supply", [Pin("4", "VDD", "supply")]),
        Group("bus", [Pin("1", "SDA", "bidirectional"), Pin("2", "SCL", "input")]),
        Group("out", [Pin("3", "INT", "output")]),
        Group("ground", [Pin("5", "GND", "ground")])])])
    pins = {p["designator"]: p for p in to_bundle_resource(symbol)["spec"]["primitives"] if p["kind"] == "pin"}
    left = [d for d, p in pins.items() if p.get("designator_margin")]
    assert set(left) == {"1", "2", "4", "5"} or set(left) == {"1", "2"}  # the I/O side moves as one column
    assert all(pins[d]["designator_margin"] == f"{margin}mil" for d in left)
    assert "designator_margin" not in pins["3"]  # a side without I/O pins keeps Altium's default


def test_bundle_resource_writes_every_part_of_a_multi_part_symbol():
    from etch_for_altium.symbol_style import Group, Part, Pin, boxed, to_bundle_resource
    symbol = boxed("TWO_PART", "U", [
        Part("A", [Group("io", [Pin("1", "IN", "input")], side="left"), Group("out", [Pin("2", "OUT", "output")], side="right")]),
        Part("PWR", [Group("vcc", [Pin("3", "VCC", "supply")]), Group("gnd", [Pin("4", "GND", "ground")])], kind="power")])
    resource = to_bundle_resource(symbol)
    assert resource["spec"]["part_count"] == 2
    parts = {p["designator"]: p["part"] for p in resource["spec"]["primitives"] if p["kind"] == "pin"}
    assert parts == {"1": 1, "2": 1, "3": 2, "4": 2}
    bodies = [p["part"] for p in resource["spec"]["primitives"] if p["kind"] == "rectangle"]
    assert bodies == [1, 2]


def test_bundle_resource_keeps_the_single_part_short_form():
    from etch_for_altium.symbol_style import Group, Part, Pin, boxed, to_bundle_resource
    resource = to_bundle_resource(boxed("ONE", "U", [Part("A", [Group("io", [Pin("1", "IN", "input")])])]))
    assert "part_count" not in resource["spec"]
    assert all("part" not in p for p in resource["spec"]["primitives"] if p["kind"] == "pin")
