"""etch-default 1.1.0: courtyard, body width, no-connect pins, clone designators, footprint designator string,
mask and paste, opposite-edge connector contacts and the pin-1 marker (docs/DRAWING-PROFILE.md)."""
import json
from pathlib import Path

import pytest

from etch_for_altium import drawing_profile as dp
from etch_for_altium.footprint_quality import (IU_PER_MM, courtyard_findings, lint_footprint_bundle,
                                               mask_paste_findings, pin1_marker_findings)
from etch_for_altium.library_form import expand
from etch_for_altium.symbol_lint import lint_bundle, lint_library_bundle, lint_symbol
from etch_for_altium.symbol_style import Group, Part, Pin, SymbolStyleError, boxed, to_bundle_resource

ROOT = Path(__file__).resolve().parents[1]


def mm(value: float) -> int:
    return int(IU_PER_MM * __import__("decimal").Decimal(str(value)))


def _child(tmp_path, **extra):
    path = tmp_path / "house.json"
    path.write_text(json.dumps({"schema": dp.SCHEMA, "version": "1.1.0", "name": "house", "extends": "etch-default", **extra}))
    return dp.load(path)


def _pad(designator, x, y, w, h, **extra):
    return {"kind": "pad", "designator": designator, "layer": "TopLayer", "x_internal": mm(x), "y_internal": mm(y),
            "x_size_internal": mm(w), "y_size_internal": mm(h), "rotation_deg": "0",
            "solder_mask_expansion_mode": "rule", "paste_mask_expansion_mode": "rule", "paste_mask_enabled": True, **extra}


def _courtyard(x0, y0, x1, y1, width=0.05, layer="Mechanical15"):
    corners = [(x0, y0), (x1, y0), (x1, y1), (x0, y1), (x0, y0)]
    return [{"kind": "track", "layer": layer, "x1_internal": mm(a[0]), "y1_internal": mm(a[1]),
             "x2_internal": mm(b[0]), "y2_internal": mm(b[1]), "width_internal": mm(width)} for a, b in zip(corners, corners[1:])]


def _chip(margin=0.25, width=0.05):
    pads = [_pad("1", -0.8, 0, 0.9, 1.0), _pad("2", 0.8, 0, 0.9, 1.0)]
    return pads + _courtyard(-1.25 - margin, -0.5 - margin, 1.25 + margin, 0.5 + margin, width)


def test_profile_version_and_dropped_rules():
    profile = dp.load("etch-default")
    assert profile.data["version"] == "1.4.0"
    assert profile.get("footprint.courtyard_margin_mm") == 0.25
    assert profile.get("footprint.courtyard_line_width_mm") == 0.05
    assert profile.get("symbol.body.minimum_width_mil", None) is None
    assert profile.get("symbol.pin_placement.unused_side", None) is None
    assert profile.get("footprint.designator.count") == 0


def test_courtyard_margin_and_line_width():
    assert courtyard_findings("C0603", _chip()) == []
    assert [f["check"] for f in courtyard_findings("C0603", _chip(margin=0.12))] == ["courtyard_margin"]
    assert [f["check"] for f in courtyard_findings("C0603", _chip(width=0.1))] == ["courtyard_line_width"]
    assert courtyard_findings("C0603", _chip()[:2])[0]["reason"] == "no courtyard"


def test_symbol_body_follows_the_pins_without_a_minimum_width():
    built = boxed("U-TINY", "U", [Part("X", [Group("i", [Pin("1", "A", "input"), Pin("2", "B", "input")])])])
    width = built["parts"][0]["body"][2]
    assert width == 300  # name margin + one name + one-edge gap; the old 400 mil floor is gone
    assert lint_bundle({"library_kind": "SchLib", "resources": [to_bundle_resource(built)]})["errors"] == 0


def test_nc_pins_are_passive_and_visible():
    with pytest.raises(SymbolStyleError, match="no-connect"):
        boxed("U-NC", "U", [Part("X", [Group("i", [Pin("1", "IN", "input")]),
                                       Group("nc", [Pin("2", "NC", "unused", electrical="power")])])])
    built = boxed("U-NC", "U", [Part("X", [Group("i", [Pin("1", "IN", "input")]),
                                           Group("nc", [Pin("2", "NC", "unused")])])])
    nc = next(p for p in built["parts"][0]["pins"] if p["name"] == "NC")
    assert nc["electrical"] == "passive" and nc["side"] == "left"  # no "unused pins right" rule any more
    prims = expand({"library_kind": "SchLib", "resources": [to_bundle_resource(built)]})["resources"][0]["spec"]["primitives"]
    assert [f for f in lint_symbol("U-NC", prims) if f["rule"] == "L-NC"] == []
    bad = [dict(p, electrical=7, hidden=True) if p.get("kind") == "pin" and p.get("name") == "NC" else p for p in prims]
    messages = [f["message"] for f in lint_symbol("U-NC", bad) if f["rule"] == "L-NC"]
    assert messages == ["no-connect pin 2 must be passive", "no-connect pin 2 is hidden; no-connect pins stay visible"]
    relay = [dict(p, name="NC_A", electrical=7) if p.get("kind") == "pin" and p.get("name") == "NC" else p for p in prims]
    assert [f for f in lint_symbol("U-NC", relay) if f["rule"] == "L-NC"] == []  # normally-closed contact, not no-connect


def test_exact_copy_keeps_an_autopositioned_designator():
    built = boxed("U-CP", "U", [Part("X", [Group("i", [Pin("1", "IN", "input")])])])
    source = expand({"library_kind": "SchLib", "resources": [to_bundle_resource(built)]})["resources"][0]["spec"]["primitives"]
    moved = [dict(p, at_internal=[123, 456]) if p.get("kind") == "designator" else p for p in source]
    bundle = {"library_kind": "SchLib", "resources": [{"kind": "symbol", "name": "U-CP", "spec": {"primitives": moved}}]}
    assert lint_bundle(bundle, exact_clones=["U-CP"], clone_sources={"U-CP": source})["findings"] == []
    fixed = [dict(p, autoposition=False) if p.get("kind") == "designator" else p for p in moved]
    bundle["resources"][0]["spec"]["primitives"] = fixed
    assert lint_bundle(bundle, exact_clones=["U-CP"], clone_sources={"U-CP": source})["errors"] == 1


def test_footprint_mask_and_paste_come_from_the_rules():
    leads = [_pad(str(i), -1.5 + i * 0.5, -1.4, 0.25, 0.8) for i in range(1, 6)]
    ep = _pad("EP", 0, 0, 1.6, 1.6, paste_mask_expansion_mode="manual", paste_mask_expansion_internal=-mm(0.2))
    assert mask_paste_findings("QFN", leads + [ep]) == []
    split = dict(ep, designator="21", paste_mask_mode="rule", paste_mask_enabled=False)  # big land, paste split
    assert mask_paste_findings("QFN", leads + [split]) == []
    grown = dict(ep, paste_mask_expansion_internal=mm(0.05))
    assert [f["check"] for f in mask_paste_findings("QFN", leads + [grown])] == ["per_pad_paste"]
    lead_paste = dict(leads[0], paste_mask_expansion_mode="manual", paste_mask_expansion_internal=-mm(0.02))
    assert [f["check"] for f in mask_paste_findings("QFN", [lead_paste] + leads[1:] + [ep])] == ["per_pad_paste"]
    mask = dict(leads[0], solder_mask_expansion_mode="manual", solder_mask_expansion_internal=mm(0.05))
    assert [f["check"] for f in mask_paste_findings("QFN", [mask] + leads[1:])] == ["per_pad_solder_mask"]
    assert mask_paste_findings("QFN", [mask] + leads[1:], declared_mask_overrides=True) == []


def test_opposite_edge_contacts_connector(tmp_path):
    groups = [Group("tip", [Pin("1", "TIP", "passive"), Pin("2", "RING", "passive")]),
              Group("sleeve", [Pin("3", "GND", "ground")]),
              Group("switch", [Pin("4", "TIP_SW", "passive"), Pin("5", "RING_SW", "passive")], side="left")]
    with pytest.raises(SymbolStyleError, match="declared edge"):
        boxed("J-JACK", "J", [Part("J", groups)], kind="connector", edge="right", connector_class="audio-jack")
    built = boxed("J-JACK", "J", [Part("J", groups)], kind="connector", edge="right",
                  connector_class="opposite-edge-contacts")
    assert built["connector_order"] == "opposite-edge"
    assert {p["side"] for p in built["parts"][0]["pins"]} == {"left", "right"}
    bundle = {"library_kind": "SchLib", "resources": [to_bundle_resource(built)]}
    rules = {f["message"] for f in lint_bundle(bundle)["findings"]}
    assert any("one edge" in message for message in rules)  # not classified: the default lint still asks for one edge
    house = _child(tmp_path, symbol={"connectors": {"part_overrides": {"J-JACK": "opposite-edge-contacts"}}})
    assert lint_bundle(bundle, house)["errors"] == 0


def test_pin1_marker_any_mark_by_default_dot_when_the_house_asks(tmp_path):
    pads = [_pad(str(i), i * 0.65, 0, 0.4, 1.0) for i in range(1, 7)]
    assert pin1_marker_findings("SOT23-6", pads) == []
    house = _child(tmp_path, footprint={"pin1_marker": {"filled_overlay_dot_required": True}})
    assert [f["check"] for f in pin1_marker_findings("SOT23-6", pads, house)] == ["pin1_marker"]
    dot = {"kind": "arc", "layer": "TopOverlay", "center_x_internal": 0, "center_y_internal": mm(1), "radius_internal": mm(0.1),
           "width_internal": mm(0.2)}
    assert pin1_marker_findings("SOT23-6", pads + [dot], house) == []
    assert pin1_marker_findings("C0603", _chip(), house) == []  # two-terminal parts need no pin-1 mark


def _demo_footprint_lint():
    bundle = json.loads((ROOT / "examples/demo-usb-ldo/EtchDemoFootprints.desired.json").read_text())
    report, lines = lint_library_bundle(bundle)
    assert report["footprints"] > 0
    return bundle, report, lines


def test_demo_footprints_follow_the_default_profile():
    bundle, report, lines = _demo_footprint_lint()
    # The demo library predates etch-default 1.3.0: its SOT-23-5 and SOIC-8 lands are still rectangular
    # (footprint.pad_shape), which the lint reports; nothing else may fire.
    assert [f for f in report["findings"] if f["rule"] not in ("courtyard_line_width", "pad_shape")] == [], lines
    # owner H196: USB_C_RECEPT_TOP_16P matches no family; its long signal lands (aspect >= 2.5) want rounded corners
    assert {f["footprint"] for f in report["findings"] if f["rule"] == "pad_shape"} <= {"SOT95P280X145-5N", "SOIC127P600X175-8N",
                                                                                        "USB_C_RECEPT_TOP_16P"}
    assert '".Designator"' not in json.dumps(bundle)


def test_demo_footprints_courtyard_line_width():
    _, report, lines = _demo_footprint_lint()
    assert [f for f in report["findings"] if f["rule"] == "courtyard_line_width"] == [], lines


def test_footprint_lint_report_shape():
    report = lint_footprint_bundle({"library_kind": "PcbLib", "resources": [
        {"kind": "footprint", "name": "C0603", "spec": {"primitives": _chip(margin=0.1)}}]})
    assert report["status"] == "violations" and report["findings"][0]["rule"] == "courtyard_margin"
