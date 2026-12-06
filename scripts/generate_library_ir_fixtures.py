from __future__ import annotations

"""Generate canonical schematic/component/library IR acceptance fixtures."""

from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))

from etch_for_altium.ecad_ir import content_hash as footprint_hash, load as load_footprint
from etch_for_altium.library_ir import (COMPONENT_SCHEMA, RELEASE_SCHEMA, SYMBOL_SCHEMA,
                                          VERSION, content_hash, dump, load)
from etch_for_altium.managed_symbol import managed_symbol_request
from etch_for_altium.symbol_style import Group, Part, Pin, boxed, glyph, to_symbol_ir_geometry

FIXTURE_ROOT = ROOT / "fixtures"
OUT = FIXTURE_ROOT / "library-ir"
RULE_SOURCE = "docs/SYMBOL-STYLE.md"


def pin(identifier, designator, name, role, electrical=None, interface=None, signal_role=None, domain=None, **extra):
    """A role-tagged pin; symbol_style decides its side, row and length."""
    pair = extra.pop("pair_id", None); polarity = extra.pop("polarity", None)
    meta = {"id": identifier, "interface": interface, "signal_role": signal_role or role, "power_domain": domain, **extra}
    return Pin(str(designator), name, role, electrical=electrical, pair=pair, polarity=polarity, extra=meta)


def symbol(identifier, name, built, description):
    geometry = to_symbol_ir_geometry(built)
    return {"schema": SYMBOL_SCHEMA, "version": VERSION, "id": identifier, "name": name,
            "description": description, "designator_prefix": built["prefix"], "symbol_kind": geometry["symbol_kind"],
            "units": "mil", "parts": geometry["parts"], "pins": geometry["pins"], "graphics": geometry["graphics"],
            "parameters": {"RulesSource": RULE_SOURCE, "FixtureClassification": "GENERIC"},
            "citations": [{"id": "house-rules", "source": RULE_SOURCE,
                           "locator": "complete schematic symbol ruleset"}],
            "provenance": [{"id": "fixture", "classification": "generic",
                            "citation_ids": ["house-rules"], "scope": "acceptance fixture only"}],
            "rules": {"grid_mil": 100, "body_line_color": "#800000",
                      "body_fill_color": "#FFFFB0", "glyph_color": "#0000FF",
                      "a3_envelope_mil": [14500, 9500], "normal_fit_height_mil": 5400},
            "invariants": {"expected_part_count": len(geometry["parts"]), "expected_pin_count": len(geometry["pins"])}}


def resistor():
    return symbol("r-golden", "R-GOLDEN", glyph("resistor", "R-GOLDEN", "R"), "Reference-style resistor")


def polarized_capacitor():
    return symbol("c-polarized-golden", "C-POLARIZED-GOLDEN", glyph("capacitor-polarized", "C-POLARIZED-GOLDEN", "C"),
                  "Polarized capacitor with reviewed plus placement")


def connector():
    built = boxed("J-CONNECTOR-GOLDEN", "J", [Part("USB CONNECTOR", [
        Group("power", [pin("vbus", 1, "VBUS", "supply", "power", "POWER", "supply", "VBUS")]),
        Group("usb", [pin("dp", 2, "USB_DP", "bidirectional", "passive", "USB", pair_id="usb", polarity="p"),
                      pin("dn", 3, "USB_DN", "bidirectional", "passive", "USB", pair_id="usb", polarity="n")]),
        Group("ground", [pin("gnd", 4, "GND", "ground", "power", "POWER", "ground", "VBUS")])])],
        kind="connector", edge="left")
    return symbol("j-connector-golden", "J-CONNECTOR-GOLDEN", built, "Boxed connector with intact differential interface")


def converter():
    built = boxed("U-CONVERTER-GOLDEN", "U", [Part("SWITCH MODE CONVERTER", [
        Group("supply", [pin("vin", 1, "VIN", "supply", "power", domain="INPUT")]),
        Group("control", [pin("en", 2, "EN", "input", signal_role="control")]),
        Group("ground", [pin("gnd", 5, "GND", "ground", "power", domain="INPUT")]),
        Group("switch", [pin("sw", 3, "SW", "output", signal_role="switch-node")]),
        Group("feedback", [pin("fb", 4, "FB", "input", signal_role="feedback")], side="right")])])
    return symbol("u-converter-golden", "U-CONVERTER-GOLDEN", built, "Converter flow: FB right below SW with one free row")


def qfn():
    built = boxed("U-QFN-GOLDEN", "U", [Part("QFN", [
        Group("supply", [pin("vdd", 1, "VDD", "supply", "power", domain="CORE")]),
        Group("input", [pin("in", 2, "IN", "input")]),
        Group("ground", [pin("gnd", 4, "GND", "ground", "power", domain="CORE")]),
        Group("thermal", [pin("dap", "DAP", "DAP", "ground", "power", domain="CORE")]),
        Group("output", [pin("out", 3, "OUT", "output")])])])
    return symbol("u-qfn-golden", "U-QFN-GOLDEN", built, "QFN DAP placement and naming fixture")


def ddr():
    parts = []
    for suffix, base in (("A", 0), ("B", 20)):
        interface, s = "DDR_" + suffix, suffix.lower()
        parts.append(Part(f"DDR CHANNEL {suffix}", [
            Group("clock", [pin(f"{s}-ckp", f"AA{base+1}", f"CK_{suffix}_P", "input", "input", interface, "clock", functional_group="clock", pair_id=f"ck-{s}", polarity="p"),
                            pin(f"{s}-ckn", f"AA{base+2}", f"CK_{suffix}_N", "input", "input", interface, "clock", functional_group="clock", pair_id=f"ck-{s}", polarity="n")]),
            Group("special", [pin(f"{s}-zq", f"AA{base+3}", "ZQ", "passive", "passive", interface, "calibration", functional_group="special")]),
            Group("address", [pin(f"{s}-a0", f"AA{base+4}", "A0", "input", "input", interface, "address", functional_group="address"),
                              pin(f"{s}-a1", f"AA{base+5}", "A1", "input", "input", interface, "address", functional_group="address")]),
            Group("data", [pin(f"{s}-dq0", f"AA{base+6}", "DQ0", "bidirectional", "bidirectional", interface, "data", functional_group="data"),
                           pin(f"{s}-dq1", f"AA{base+7}", "DQ1", "bidirectional", "bidirectional", interface, "data", functional_group="data")],
                  side="right")]))
    parts.append(Part("DDR POWER", [
        Group("vdd", [pin("vdd-1", "AB1", "VDD_DDR", "supply", "power", "POWER", "supply", "DDR", rail_id="vdd-ddr"),
                      pin("vdd-2", "AB2", "VDD_DDR", "supply", "power", "POWER", "supply", "DDR", rail_id="vdd-ddr")]),
        Group("gnd", [pin("gnd-1", "AB3", "GND_DDR", "ground", "power", "POWER", "ground", "DDR", rail_id="gnd-ddr"),
                      pin("gnd-2", "AB4", "GND_DDR", "ground", "power", "POWER", "ground", "DDR", rail_id="gnd-ddr")])], kind="power"))
    return symbol("u-ddr-golden", "U-DDR-GOLDEN", boxed("U-DDR-GOLDEN", "U", parts),
                  "Multipart DDR with atomic A/B channels and balanced power")


def soc():
    parts = [
        Part("PCIE", [
            Group("rx", [pin("pcie-rxp", 201, "PCIE_RX_P", "input", "input", "PCIE", pair_id="pcie-rx", polarity="p"),
                         pin("pcie-rxn", 202, "PCIE_RX_N", "input", "input", "PCIE", pair_id="pcie-rx", polarity="n")]),
            Group("tx", [pin("pcie-txp", 203, "PCIE_TX_P", "output", "output", "PCIE", pair_id="pcie-tx", polarity="p"),
                         pin("pcie-txn", 204, "PCIE_TX_N", "output", "output", "PCIE", pair_id="pcie-tx", polarity="n")])]),
        Part("GPIO", [
            Group("gpio-left", [pin("gpio0", 205, "GPIO0", "bidirectional", "bidirectional", "GPIO")]),
            Group("gpio-right", [pin("gpio1", 206, "GPIO1", "bidirectional", "bidirectional", "GPIO")], side="right")]),
        Part("POWER", [
            Group("vcc", [pin("vcc", 207, "VCC_CORE", "supply", "power", "POWER", "supply", "CORE", rail_id="vcc")]),
            Group("gnd", [pin("gnd", 208, "GND_CORE", "ground", "power", "POWER", "ground", "CORE", rail_id="gnd")])], kind="power")]
    return symbol("u-soc-golden", "U-SOC-GOLDEN", boxed("U-SOC-GOLDEN", "U", parts),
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
    # Every golden symbol must pass the style lint as the managed SchLib write request it becomes.
    managed_symbol_request("lint-only.SchLib", "0" * 64, symbol_docs)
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
