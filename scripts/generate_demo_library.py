#!/usr/bin/env python3
"""Public demo SchLib bundle (examples/demo-usb-ldo), drawn by construction (docs/SYMBOL-STYLE.md).

Every symbol is described by its pins (role, group) and built by ``etch_for_altium.symbol_style``; the
bundle is linted with ``etch_for_altium.symbol_lint`` before it is written.
"""
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))

from etch_for_altium.symbol_lint import format_findings, lint_bundle  # noqa: E402
from etch_for_altium.symbol_style import Group, Part, Pin, boxed, glyph, to_bundle_resource  # noqa: E402
sys.path.insert(0, str(ROOT / "scripts"))
from generate_demo_footprints import LINKS as FOOTPRINTS  # noqa: E402


def symbols():
    return [
        glyph("resistor", "RES", "R", description="Chip resistor"),
        glyph("capacitor", "CAP", "C", description="Ceramic capacitor"),
        glyph("led", "LED", "LED", description="Light-emitting diode"),
        glyph("testpoint", "TP", "TP", description="Test point"),
        boxed("LDO_3V3_SOT23-5", "U", [Part("LDO", [
            Group("input", [Pin("1", "VIN", "supply")]),
            Group("control", [Pin("3", "EN", "input")]),
            Group("ground", [Pin("2", "GND", "ground")]),
            Group("output", [Pin("5", "VOUT", "output", electrical="power")]),
            Group("unused", [Pin("4", "NC", "unused")], side="right")])],  # NC beside the output (author choice)
            description="3.3 V 600 mA LDO regulator, SOT-23-5 (AP2112K-3.3 pinout)"),
        # Input connector at the left of a sheet: its pins face the circuit on the right.
        boxed("USB_C_POWER", "X", [Part("USB-C", [
            Group("vbus", [Pin("1", "VBUS", "supply")]),
            Group("cc", [Pin("2", "CC1", "passive"), Pin("3", "CC2", "passive")]),
            Group("ground", [Pin("4", "GND", "ground")]),
            Group("shield", [Pin("5", "SHIELD", "ground", electrical="passive")])])],
            description="USB Type-C receptacle, power only (VBUS, CC1, CC2, GND, shield)", kind="connector", edge="right",
            connector_class="usb"),
        # 3.3 V output header at the right of a sheet: pins face the circuit on the left.
        boxed("HDR_1X2", "X", [Part("HEADER", [
            Group("supply", [Pin("1", "3V3", "supply")]),
            Group("ground", [Pin("2", "GND", "ground")])])],
            description="Pin header 1x2, 2.54 mm: 3.3 V output", kind="connector", edge="left",
            connector_class="pin-header"),
        # I2C host connector: the host drives the bus into the board, so it sits left with pins facing right.
        boxed("HDR_1X6", "X", [Part("HEADER", [
            Group("supply", [Pin("1", "3V3", "supply")]),
            Group("i2c", [Pin("2", "SDA", "passive"), Pin("3", "SCL", "passive"), Pin("4", "ALERT", "passive")]),
            Group("spare", [Pin("6", "NC", "unused")]),
            Group("ground", [Pin("5", "GND", "ground")])])],
            description="Pin header 1x6, 2.54 mm: I2C host connector", kind="connector", edge="right",
            connector_class="pin-header"),
        boxed("TEMP_SENSOR_I2C", "U", [Part("SENSOR", [
            Group("supply", [Pin("8", "VDD", "supply")]),
            Group("i2c", [Pin("1", "SDA", "bidirectional"), Pin("2", "SCL", "input")]),
            Group("address", [Pin("7", "A0", "input"), Pin("6", "A1", "input"), Pin("5", "A2", "input")]),
            Group("ground", [Pin("4", "GND", "ground")]),
            Group("alert", [Pin("3", "OS", "output", electrical="open-collector")])])],
            description="Digital temperature sensor, I2C, SOIC-8 (LM75 pinout)"),
    ]


def main() -> int:
    out = sys.argv[1] if len(sys.argv) > 1 else str(ROOT / "examples/demo-usb-ldo/EtchDemo.desired.json")
    resources = [to_bundle_resource(item) for item in symbols()]
    for resource in resources:  # footprint links into EtchDemoFootprints (scripts/generate_demo_footprints.py)
        footprint, pin_map = FOOTPRINTS[resource["name"]]
        resource["spec"]["implementations"] = [{"model_name": footprint, "map_as_string": pin_map}]
    bundle = {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": "SchLib",
              "library_name": "EtchDemo", "resources": resources}
    report = lint_bundle(bundle)
    if report["errors"]:
        print("\n".join(format_findings(report)), file=sys.stderr)
        return 1
    with open(out, "w", encoding="utf-8") as handle:
        json.dump(bundle, handle, indent=1, sort_keys=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
