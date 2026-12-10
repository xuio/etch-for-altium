import json
from pathlib import Path

import pytest

from etch_for_altium import drawing_profile as dp
from etch_for_altium.etch_sheet_lint import passive_visible_parameters
from etch_for_altium.footprint_quality import designator_text_findings, extrusion_findings
from etch_for_altium.symbol_lint import lint_bundle
from etch_for_altium.symbol_style import (Group, Part, Pin, SymbolStyleError, boxed, dense_pin_length, rules,
                                          to_bundle_resource)

ROOT = Path(__file__).resolve().parents[1]
SECTIONS = ("precedence", "rule_classes", "symbol", "sheet", "footprint", "model3d", "naming", "clone_import", "board", "gates")


def _write(path: Path, document: dict) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(document))
    return path


def _child(**extra):
    return {"schema": dp.SCHEMA, "version": "1.0.0", "name": "child", "extends": "etch-default", **extra}


def test_default_profile_matches_the_schema():
    schema = json.loads((ROOT / "schemas/drawing-profile.schema.json").read_text())
    document = json.loads((ROOT / "src/etch_for_altium/profiles/etch-default.json").read_text())
    assert set(schema["required"]) <= set(document)
    assert set(document) <= set(schema["properties"])
    assert document["schema"] == schema["properties"]["schema"]["const"]
    item = schema["properties"]["exceptions"]["items"]
    assert set(item["required"]) == {"target", "rule", "value", "reason"} == set(item["properties"])


def test_every_default_rule_is_in_the_coverage_table():
    doc = (ROOT / "docs/DRAWING-PROFILE.md").read_text()
    covered = set(__import__("re").findall(r"`([a-z_0-9]+(?:\.[a-z_0-9]+)*)`", doc))
    profile = dp.load("etch-default")
    missing = [key for section in SECTIONS for key in dp.leaf_keys(profile.data[section], section)
               if not any(key == c or key.startswith(c + ".") for c in covered)]
    assert missing == []


def test_extends_merges_objects_and_replaces_lists(tmp_path):
    path = _write(tmp_path / "p.json", _child(symbol={"body": {"opposing_label_gap_mil": 150},
                                                      "designator_prefixes": {"approved": ["U"]}}))
    profile = dp.load(path)
    assert profile.get("symbol.body.opposing_label_gap_mil") == 150
    assert profile.get("symbol.body.maximum_width_mil") == 3000
    assert profile.get("symbol.designator_prefixes.approved") == ["U"]
    assert profile.identity()["extends"] == ["etch-default"]
    assert profile.hash != dp.load("etch-default").hash


def test_exception_without_reason_is_a_load_error(tmp_path):
    path = _write(tmp_path / "p.json", _child(exceptions=[{"target": "U-X:1", "rule": "symbol.body.minimum_width_mil",
                                                           "value": 900}]))
    with pytest.raises(dp.ProfileError, match="reason"):
        dp.load(path)


def test_project_file_is_found_from_a_subdirectory(tmp_path):
    _write(tmp_path / ".etch" / "profile.json", _child(name="house"))
    (tmp_path / "lib").mkdir()
    assert dp.load(start=tmp_path / "lib").name == "house"
    with pytest.raises(dp.ProfileError):
        dp.load("no-such-profile")


def test_cycle_is_refused(tmp_path):
    _write(tmp_path / "a.json", {"schema": dp.SCHEMA, "version": "1.0.0", "name": "a", "extends": "b.json"})
    _write(tmp_path / "b.json", {"schema": dp.SCHEMA, "version": "1.0.0", "name": "b", "extends": "a.json"})
    with pytest.raises(dp.ProfileError, match="cycle"):
        dp.load(tmp_path / "a.json")


def test_dense_rule_is_any_high_pin_or_three_character_ball():
    assert dense_pin_length("U", ["1", "2", "200"]) == 300
    assert dense_pin_length("U", ["A1", "B2", "AA1"]) == 300
    assert dense_pin_length("U", ["1", "2", "DAP"]) == 200
    assert dense_pin_length("J", ["1", "250"]) == 200


def test_dense_part_gets_the_large_font_and_lint_agrees():
    symbol = boxed("U-BIG", "U", [Part("IO", [Group("in", [Pin("A1", "IN", "input")]),
                                              Group("out", [Pin("AB12", "OUT", "output")])])])
    assert symbol["font"] == ["Times New Roman", 12]
    resource = to_bundle_resource(symbol)
    assert resource["spec"]["primitives"][0]["font_spec"]["size"] == 12
    assert lint_bundle({"library_kind": "SchLib", "resources": [resource]})["errors"] == 0


def test_single_rail_power_unit_balances_both_edges():
    part = Part("VSS", [Group(f"g{i}", [Pin(str(i), f"VSS{i}", "ground")]) for i in range(1, 5)], kind="power")
    built = boxed("U-PWR", "U", [part])
    sides = {pin["side"] for pin in built["parts"][0]["pins"]}
    assert sides == {"left", "right"}
    resource = to_bundle_resource(built)
    assert lint_bundle({"library_kind": "SchLib", "resources": [resource]})["errors"] == 0


def test_unused_classes_are_separate_groups():
    with pytest.raises(SymbolStyleError, match="own group"):
        boxed("U-NC", "U", [Part("X", [Group("in", [Pin("1", "IN", "input")]),
                                       Group("spare", [Pin("2", "NC", "unused"), Pin("3", "DNU", "unused")])])])
    built = boxed("U-NC", "U", [Part("X", [Group("in", [Pin("1", "IN", "input")]),
                                           Group("nc", [Pin("2", "NC", "unused")]),
                                           Group("dnu", [Pin("3", "DNU", "unused")])])])
    assert lint_bundle({"library_kind": "SchLib", "resources": [to_bundle_resource(built)]})["errors"] == 0


def test_profile_exception_widens_a_unit_and_lint_follows(tmp_path):
    spec = [Part("X", [Group("in", [Pin("1", "IN", "input")]), Group("out", [Pin("2", "OUT", "output")])])]
    path = _write(tmp_path / "p.json", _child(exceptions=[{"target": "U-W:1", "rule": "symbol.body.minimum_width_mil",
                                                           "value": 1500, "reason": "native render review"}]))
    profile = dp.load(path)
    built = boxed("U-W", "U", spec, profile=profile)
    assert built["parts"][0]["body"][2] == 1500
    bundle = {"library_kind": "SchLib", "resources": [to_bundle_resource(built, profile)]}
    assert lint_bundle(bundle, profile)["errors"] == 0
    assert lint_bundle(bundle)["errors"] == 1  # the default profile has no such exception
    assert rules(profile).reviewed_minimum("U-W", 1) == 1500


def test_envelope_cap_is_hard_even_with_an_exception():
    pins = [Pin(str(i), f"IO{i}", "input") for i in range(1, 100)]
    with pytest.raises(SymbolStyleError, match="envelope"):
        boxed("U-TALL", "U", [Part("IO", [Group("io", pins)], atomic_height_exception="one bus")])


def test_passive_value_text_rules():
    assert passive_visible_parameters("R", {"Tolerance": "1%"}) == {"Comment"}
    assert passive_visible_parameters("R", {"Tolerance": "5%"}) == {"Comment", "Tolerance"}
    assert passive_visible_parameters("C", {}) == {"Comment", "Voltage Rating"}
    assert passive_visible_parameters("C", {"Capacitor Class": "LOW-ESR"}) == {"Comment", "Voltage Rating",
                                                                                 "Tolerance", "Dielectric"}


def test_footprint_designator_and_extrusion_checks():
    assert designator_text_findings("FP", [{"kind": "text", "text": "TOP", "layer": "Mechanical 2"}]) == []
    special = {"kind": "text", "is_designator": True, "text": ".Designator", "size_internal": 400_000,
               "width_internal": 60_000, "rotation_deg": "0", "layer": "TopOverlay"}
    bad = [special, {"kind": "text", "text": "R1", "layer": "TopOverlay"}]
    checks = sorted(f["check"] for f in designator_text_findings("FP", bad))
    assert checks == ["footprint_designator", "footprint_literal_text"]
    assert extrusion_findings("FP", [{"kind": "component-body", "embedded": False}])[0]["check"] == \
        "no_simple_extruded_3d_bodies"
    assert extrusion_findings("FP", [{"kind": "component-body", "embedded": True}]) == []


def test_environment_selects_the_profile_for_scripts(tmp_path, monkeypatch):
    path = _write(tmp_path / "p.json", _child(name="env-house"))
    monkeypatch.setenv("ETCH_DRAWING_PROFILE", str(path))
    monkeypatch.setattr(dp, "_ACTIVE", None)
    assert dp.active().name == "env-house"
    monkeypatch.setattr(dp, "_ACTIVE", None)


def test_passive_symbol_may_show_its_value_text_parameters():
    from etch_for_altium.symbol_lint import lint_symbol
    from etch_for_altium.symbol_style import glyph
    prims = to_bundle_resource(glyph("capacitor", "CAP", "C"))
    bundle = {"library_kind": "SchLib", "resources": [prims]}
    from etch_for_altium.library_form import expand
    full = expand(bundle)["resources"][0]["spec"]["primitives"]
    voltage = {**[p for p in full if p.get("kind") == "parameter"][0], "name": "Voltage Rating", "value": "16V"}
    supplier = {**voltage, "name": "Supplier", "value": "X"}
    rules_hit = [f["message"] for f in lint_symbol("CAP", full + [voltage, supplier])]
    assert rules_hit == ["parameter Supplier is visible; only designator and comment show"]


def _header(connector_class=None, profile=None):
    return boxed("HDR_1X5", "J", [Part("H", [Group("s", [Pin("1", "3V3", "supply")]),
                                             Group("i", [Pin("2", "SDA", "passive"), Pin("3", "SCL", "passive")]),
                                             Group("n", [Pin("4", "NC", "unused")]),
                                             Group("g", [Pin("5", "GND", "ground")])])],
                 kind="connector", edge="right", connector_class=connector_class, profile=profile)


def test_connector_class_picks_physical_or_functional_order(tmp_path):
    physical = _header("pin-header")
    rows = [(p["designator"], p["at"][1]) for p in physical["parts"][0]["pins"]]
    assert rows == [("1", -100), ("2", -200), ("3", -300), ("4", -400), ("5", -500)]
    assert physical["connector_order"] == "physical"
    assert lint_bundle({"library_kind": "SchLib", "resources": [to_bundle_resource(physical)]})["errors"] == 0
    functional = _header("usb")
    assert functional["connector_order"] == "functional"
    assert functional["parts"][0]["body"][1] < physical["parts"][0]["body"][1]  # blank rows between groups
    assert _header()["connector_order"] == "functional"  # unclassified default
    path = _write(tmp_path / "p.json", _child(symbol={"connectors": {"part_overrides": {"HDR_1X5": "terminal-block"}}}))
    assert _header(profile=dp.load(path))["connector_order"] == "physical"
    with pytest.raises(SymbolStyleError, match="connector class"):
        _header("banana")


def test_physical_header_with_only_power_pins_keeps_every_pin():
    # A 1x2 power header (3V3 + GND) becomes one block of supplies and grounds in physical order; it used to be
    # left out of the row placement ("no pins").
    power = boxed("HDR_1X2", "J", [Part("H", [Group("s", [Pin("1", "3V3", "supply")]),
                                              Group("g", [Pin("2", "GND", "ground")])])],
                  kind="connector", edge="left", connector_class="pin-header")
    assert [(p["designator"], p["at"][1]) for p in power["parts"][0]["pins"]] == [("1", -100), ("2", -200)]
    assert lint_bundle({"library_kind": "SchLib", "resources": [to_bundle_resource(power)]})["errors"] == 0

def test_exact_clones_get_only_the_clone_check():
    from etch_for_altium.library_form import expand
    resource = to_bundle_resource(_header("usb"))
    bundle = expand({"library_kind": "SchLib", "resources": [resource]})
    prims = bundle["resources"][0]["spec"]["primitives"]
    broken = [dict(p, color=255) if p.get("kind") == "pin" else p for p in prims]
    bundle["resources"][0]["spec"]["primitives"] = broken
    assert lint_bundle(bundle)["errors"] > 0
    report = lint_bundle(bundle, exact_clones=["HDR_1X5"])
    assert report["errors"] == 0 and [f["rule"] for f in report["findings"]] == ["L-CLONE"]
    assert lint_bundle(bundle, exact_clones=["HDR_1X5"], clone_sources={"HDR_1X5": broken})["findings"] == []
    assert lint_bundle(bundle, exact_clones=["HDR_1X5"], clone_sources={"HDR_1X5": prims})["errors"] == 1
