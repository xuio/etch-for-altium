from __future__ import annotations

"""Generate canonical schematic/component/library IR acceptance fixtures."""

from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))

from etch_for_altium.ecad_ir import content_hash as footprint_hash, load as load_footprint
from etch_for_altium.library_ir import (COMPONENT_SCHEMA, RELEASE_SCHEMA, SYMBOL_SCHEMA,
                                          VERSION, content_hash, dump, load)

FIXTURE_ROOT = ROOT / "fixtures"
OUT = FIXTURE_ROOT / "library-ir"
RULE_SOURCE = "hardware/altium/manual-sources/2smart-edge-controller/library-design-rules.json"


def pin(identifier, designator, name, part, x, y, side, electrical="passive", length=200,
        interface=None, role=None, domain=None, **extra):
    value = {"id": identifier, "designator": str(designator), "name": name.upper(),
             "original_name": name, "part_id": part, "at_mil": [x, y], "side": side,
             "length_mil": length, "electrical_type": electrical,
             "interface": interface, "signal_role": role, "power_domain": domain,
             "hidden": False}
    value.update(extra); return value


def part(identifier, number, name, bounds, kind="signal", exception=None):
    value = {"id": identifier, "part_id": number, "name": name,
             "kind": kind, "body_bounds_mil": bounds}
    if exception: value["atomic_height_exception"] = exception
    return value


def rect(identifier, part_id, bounds):
    return {"id": identifier, "type": "rectangle", "part_id": part_id, "bounds_mil": bounds,
            "line_color": "#800000", "fill_color": "#FFFFB0", "line_width": "smallest",
            "solid": True}


def line(identifier, part_id, points):
    return {"id": identifier, "type": "line", "part_id": part_id,
            "points_mil": points, "color": "#0000FF", "line_width": "smallest"}


def symbol(identifier, name, prefix, kind, parts, pins, graphics, description):
    return {"schema": SYMBOL_SCHEMA, "version": VERSION, "id": identifier, "name": name,
            "description": description, "designator_prefix": prefix, "symbol_kind": kind,
            "units": "mil", "parts": parts, "pins": pins, "graphics": graphics,
            "parameters": {"RulesSource": RULE_SOURCE, "FixtureClassification": "GENERIC"},
            "citations": [{"id": "house-rules", "source": RULE_SOURCE,
                           "locator": "complete schematic symbol ruleset"}],
            "provenance": [{"id": "fixture", "classification": "generic",
                            "citation_ids": ["house-rules"], "scope": "acceptance fixture only"}],
            "rules": {"grid_mil": 100, "body_line_color": "#800000",
                      "body_fill_color": "#FFFFB0", "glyph_color": "#0000FF",
                      "a3_envelope_mil": [14500, 9500], "normal_fit_height_mil": 5400},
            "invariants": {"expected_part_count": len(parts), "expected_pin_count": len(pins)}}


def resistor():
    parts = [part("element", 1, "RESISTOR", [-300, -100, 300, 100])]
    pins = [pin("pin-1", 1, "1", 1, -300, 0, "left", length=100),
            pin("pin-2", 2, "2", 1, 300, 0, "right", length=100)]
    graphics = [line("zigzag", 1, [[-200, 0], [-150, 80], [-50, -80], [50, 80], [150, -80], [200, 0]])]
    return symbol("r-golden", "R-GOLDEN", "R", "passive-glyph", parts, pins, graphics, "Reference-style resistor")


def polarized_capacitor():
    parts = [part("element", 1, "POLARIZED CAPACITOR", [-400, -200, 400, 200])]
    pins = [pin("pin-p", 1, "+", 1, -400, 0, "left", length=100),
            pin("pin-n", 2, "-", 1, 400, 0, "right", length=100)]
    graphics = [line("plate-left", 1, [[-80, -150], [-80, 150]]),
                line("plate-right", 1, [[80, -150], [80, 150]]),
                line("plus-h", 1, [[-250, 100], [-150, 100]]),
                line("plus-v", 1, [[-200, 50], [-200, 150]])]
    return symbol("c-polarized-golden", "C-POLARIZED-GOLDEN", "C", "passive-glyph", parts, pins, graphics, "Polarized capacitor with reviewed plus placement")


def connector():
    bounds = [-900, -400, 900, 400]
    pins = [pin("vbus", 1, "VBUS", 1, -900, 400, "left", "power", interface="POWER", role="supply", domain="VBUS"),
            pin("dp", 2, "USB_DP", 1, -900, 100, "left", interface="USB", role="bidirectional", pair_id="usb", polarity="p"),
            pin("dn", 3, "USB_DN", 1, -900, 0, "left", interface="USB", role="bidirectional", pair_id="usb", polarity="n"),
            pin("gnd", 4, "GND", 1, -900, -400, "left", "power", interface="POWER", role="ground", domain="VBUS")]
    return symbol("j-connector-golden", "J-CONNECTOR-GOLDEN", "J", "connector",
                  [part("connector", 1, "USB CONNECTOR", bounds)], pins, [rect("body", 1, bounds)], "Boxed connector with intact differential interface")


def converter():
    bounds = [-900, -600, 900, 600]
    pins = [pin("vin", 1, "VIN", 1, -900, 600, "left", "power", role="supply", domain="INPUT"),
            pin("en", 2, "EN", 1, -900, 300, "left", "input", role="control"),
            pin("sw", 3, "SW", 1, 900, 200, "right", "output", role="switch-node"),
            pin("fb", 4, "FB", 1, 900, 0, "right", "input", role="feedback"),
            pin("gnd", 5, "GND", 1, -900, -600, "left", "power", role="ground", domain="INPUT")]
    return symbol("u-converter-golden", "U-CONVERTER-GOLDEN", "U", "chip",
                  [part("converter", 1, "SWITCH MODE CONVERTER", bounds)], pins, [rect("body", 1, bounds)], "Converter flow: FB right below SW with one free row")


def qfn():
    bounds = [-1000, -700, 1000, 700]
    pins = [pin("vdd", 1, "VDD", 1, -1000, 700, "left", "power", domain="CORE", role="supply"),
            pin("in", 2, "IN", 1, -1000, 300, "left", "input", role="input"),
            pin("out", 3, "OUT", 1, 1000, 300, "right", "output", role="output"),
            pin("gnd", 4, "GND", 1, -1000, -500, "left", "power", domain="CORE", role="ground"),
            pin("dap", "DAP", "DAP", 1, -1000, -700, "left", "power", domain="CORE", role="ground")]
    return symbol("u-qfn-golden", "U-QFN-GOLDEN", "U", "chip", [part("core", 1, "QFN", bounds)], pins,
                  [rect("body", 1, bounds)], "QFN DAP placement and naming fixture")


def ddr():
    parts = [part("channel-a", 1, "DDR CHANNEL A", [-1500, -700, 1500, 700]),
             part("channel-b", 2, "DDR CHANNEL B", [-1500, -700, 1500, 700]),
             part("power", 3, "DDR POWER", [-1200, -500, 1200, 500], "power")]
    pins = []
    for part_id, suffix, base in ((1, "A", 0), (2, "B", 20)):
        interface = "DDR_" + suffix
        pins.extend([
            pin(f"{suffix.lower()}-ckp", f"AA{base+1}", f"CK_{suffix}_P", part_id, -1500, 700, "left", "input", 300, interface, "clock", functional_group="clock", pair_id=f"ck-{suffix.lower()}", polarity="p"),
            pin(f"{suffix.lower()}-ckn", f"AA{base+2}", f"CK_{suffix}_N", part_id, -1500, 600, "left", "input", 300, interface, "clock", functional_group="clock", pair_id=f"ck-{suffix.lower()}", polarity="n"),
            pin(f"{suffix.lower()}-zq", f"AA{base+3}", "ZQ", part_id, -1500, 300, "left", "passive", 300, interface, "calibration", functional_group="special"),
            pin(f"{suffix.lower()}-a0", f"AA{base+4}", "A0", part_id, -1500, 100, "left", "input", 300, interface, "address", functional_group="address"),
            pin(f"{suffix.lower()}-a1", f"AA{base+5}", "A1", part_id, -1500, 0, "left", "input", 300, interface, "address", functional_group="address"),
            pin(f"{suffix.lower()}-dq0", f"AA{base+6}", "DQ0", part_id, 1500, -300, "right", "bidirectional", 300, interface, "data", functional_group="data"),
            pin(f"{suffix.lower()}-dq1", f"AA{base+7}", "DQ1", part_id, 1500, -400, "right", "bidirectional", 300, interface, "data", functional_group="data")])
    pins.extend([pin("vdd-1", "AB1", "VDD_DDR", 3, -1200, 500, "left", "power", 300, "POWER", "supply", "DDR", rail_id="vdd-ddr"),
                 pin("vdd-2", "AB2", "VDD_DDR", 3, -1200, 400, "left", "power", 300, "POWER", "supply", "DDR", rail_id="vdd-ddr"),
                 pin("gnd-1", "AB3", "GND_DDR", 3, 1200, -300, "right", "power", 300, "POWER", "ground", "DDR", rail_id="gnd-ddr"),
                 pin("gnd-2", "AB4", "GND_DDR", 3, 1200, -400, "right", "power", 300, "POWER", "ground", "DDR", rail_id="gnd-ddr")])
    return symbol("u-ddr-golden", "U-DDR-GOLDEN", "U", "chip", parts, pins,
                  [rect(f"body-{i}", i, item["body_bounds_mil"]) for i, item in enumerate(parts, 1)],
                  "Multipart DDR with atomic A/B channels and balanced power")


def soc():
    parts = [part("pcie", 1, "PCIE", [-1800, -900, 1800, 900]),
             part("gpio", 2, "GPIO", [-1800, -700, 1800, 700]),
             part("power", 3, "POWER", [-1400, -600, 1400, 600], "power")]
    pins = [pin("pcie-rxp", 201, "PCIE_RX_P", 1, -1800, 800, "left", "input", 300, "PCIE", "input", pair_id="pcie-rx", polarity="p"),
            pin("pcie-rxn", 202, "PCIE_RX_N", 1, -1800, 700, "left", "input", 300, "PCIE", "input", pair_id="pcie-rx", polarity="n"),
            pin("pcie-txp", 203, "PCIE_TX_P", 1, 1800, 400, "right", "output", 300, "PCIE", "output", pair_id="pcie-tx", polarity="p"),
            pin("pcie-txn", 204, "PCIE_TX_N", 1, 1800, 300, "right", "output", 300, "PCIE", "output", pair_id="pcie-tx", polarity="n"),
            pin("gpio0", 205, "GPIO0", 2, -1800, 500, "left", "bidirectional", 300, "GPIO", "bidirectional"),
            pin("gpio1", 206, "GPIO1", 2, 1800, 300, "right", "bidirectional", 300, "GPIO", "bidirectional"),
            pin("vcc", 207, "VCC_CORE", 3, -1400, 600, "left", "power", 300, "POWER", "supply", "CORE", rail_id="vcc"),
            pin("gnd", 208, "GND_CORE", 3, 1400, -600, "right", "power", 300, "POWER", "ground", "CORE", rail_id="gnd")]
    return symbol("u-soc-golden", "U-SOC-GOLDEN", "U", "chip", parts, pins,
                  [rect(f"body-{i}", i, item["body_bounds_mil"]) for i, item in enumerate(parts, 1)],
                  "Large dense SoC split by complete interface and power domain")


def component(symbol_doc, footprint_file, category, manufacturer, mpn, parameters):
    symbol_path = f"library-ir/symbols/{symbol_doc['id']}.json"
    footprint_path = f"footprint-ir/{footprint_file}"
    footprint = load_footprint(FIXTURE_ROOT / footprint_path)
    pad_designators = [item["designator"] for item in footprint["primitives"] if item.get("type") == "pad"]
    return {"schema": COMPONENT_SCHEMA, "version": VERSION, "id": symbol_doc["id"],
            "name": symbol_doc["name"], "description": symbol_doc["description"],
            "category": category, "manufacturer": manufacturer, "mpn": mpn,
            "designator_prefix": symbol_doc["designator_prefix"],
            "symbol": {"path": symbol_path, "content_hash": content_hash(symbol_doc)},
            "footprints": [{"id": "default", "name": footprint["name"], "path": footprint_path,
                            "content_hash": footprint_hash(footprint), "default": True}],
            "pin_map": [{"symbol_pin": item["designator"], "footprint_pad": str(pad_designators[index])}
                        for index, item in enumerate(symbol_doc["pins"])],
            "parameters": parameters,
            "sourcing": [{"id": "jlc-global-fixture", "channel": "jlc-global", "supplier": "DigiKey",
                          "supplier_sku": "FIXTURE-ONLY", "status": "qualified",
                          "checked_date": "2026-08-12", "url": "https://example.invalid/fixture"}],
            "lifecycle": "acceptance-fixture", "production_approved": False,
            "provenance": {"classification": "GENERIC", "rules_source": RULE_SOURCE}}


def main():
    symbol_docs = [resistor(), polarized_capacitor(), connector(), converter(), qfn(), ddr(), soc()]
    for document in symbol_docs: dump(OUT / "symbols" / f"{document['id']}.json", document)
    specs = [
        (symbol_docs[0], "chip-0201.json", "resistor", "GENERIC", "GOLDEN-R", {"value": "1K", "tolerance": "1%", "display_tolerance": False}),
        (symbol_docs[1], "radial-cap.json", "capacitor", "GENERIC", "GOLDEN-C", {"value": "100UF", "voltage": "25V", "display_voltage": True, "tolerance": "20%", "dielectric": "ELECTROLYTIC"}),
        (symbol_docs[2], "usb-c-24.json", "connector", "GENERIC", "GOLDEN-J", {}),
        (symbol_docs[3], "qfn68-ep.json", "converter", "GENERIC", "GOLDEN-SMPS", {}),
        (symbol_docs[4], "qfn68-ep.json", "ic", "GENERIC", "GOLDEN-QFN", {}),
        (symbol_docs[5], "fcbga1088.json", "memory", "GENERIC", "GOLDEN-DDR", {}),
        (symbol_docs[6], "fcbga1088.json", "processor", "GENERIC", "GOLDEN-SOC", {})]
    components = []
    for args in specs:
        document = component(*args); components.append(document)
        dump(OUT / "components" / f"{document['id']}.json", document)
    release = {"schema": RELEASE_SCHEMA, "version": VERSION, "id": "golden-library",
               "name": "Golden library IR acceptance release", "production_approved": False,
               "components": [{"id": item["id"], "path": f"library-ir/components/{item['id']}.json",
                               "content_hash": content_hash(item)} for item in components],
               "outputs": {"schlib": "golden.SchLib", "pcblib": "golden.PcbLib",
                           "libpkg": "golden.LibPkg", "intlib": "golden.IntLib"},
               "gates": ["ir-validate", "native-inspect", "render-all-parts", "compile-intlib"],
               "rules_source": RULE_SOURCE}
    dump(OUT / "release.json", release)
    print(f"generated {len(symbol_docs)} symbols, {len(components)} components and one release manifest")


if __name__ == "__main__": main()
