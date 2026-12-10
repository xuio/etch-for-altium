"""An ``etch export``-shaped document of the public demo project (examples/demo-usb-ldo), built from its sheet book
and symbol library: the parts the book places, the book's expected netlist, the library pins' names and electrical
types, and the two-sheet hierarchy. Tests of ``etch_netquery`` ask their questions of it."""
from __future__ import annotations

import json
from pathlib import Path

from etch_for_altium import etch_design

DEMO = Path(__file__).resolve().parents[1] / "examples" / "demo-usb-ldo"


def _symbols() -> dict[str, dict]:
    library = json.loads((DEMO / "EtchDemo.desired.json").read_text(encoding="utf-8"))
    symbols = {}
    for resource in library["resources"]:
        spec = resource["spec"]
        pins = {str(p["designator"]): p for p in spec.get("primitives") or [] if p.get("kind") == "pin"}
        footprint = (spec.get("implementations") or [{}])[0].get("model_name", "")
        symbols[resource["name"]] = {"description": spec.get("description", ""), "pins": pins, "footprint": footprint}
    return symbols


def demo_export() -> dict:
    book = json.loads((DEMO / "EtchDemo.book.json").read_text(encoding="utf-8"))
    pages = {"TOP": book["project"]["doc_name"]}
    children = {child["id"].upper(): child["doc_name"] for child in book["children"]}
    pages.update(children)
    symbols = _symbols()
    components = {}
    for page, objects in [("TOP", book["objects"])] + [(child["id"].upper(), child["objects"]) for child in book["children"]]:
        for item in objects:
            if item.get("kind") != "symbol":
                continue
            symbol = symbols[item["lib_ref"]]
            components[item["designator"]] = {
                "comment": item.get("comment", ""), "description": symbol["description"],
                "library_reference": item["lib_ref"], "footprint": symbol["footprint"], "source_library": "EtchDemo.SchLib",
                "fitted": True, "parameters": {}, "sheet": pages[page], "pin_count": len(symbol["pins"]),
                "pin_names": {number: pin.get("name", "") for number, pin in symbol["pins"].items()},
                "pin_types": {number: etch_design.pin_type(pin.get("electrical", "Passive")) for number, pin in symbol["pins"].items()}}
    nets = {}
    for row in book["expected_netlist"]:
        pins = []
        for member in row["members"]:
            designator, number = member.split("::", 1)[1].rsplit(".", 1)
            pins.append(etch_design.pin_ref(designator, number))
        nets[row["net"]] = sorted(pins)
    return {"schema": etch_design.SCHEMA, "version": etch_design.VERSION,
            "project": {"name": "EtchDemoUsbLdo.PrjPcb", "parameters": {}, "variants": [],
                        "documents": sorted(set(pages.values())),
                        "sheet_hierarchy": {pages["TOP"]: sorted(children.values()), **{doc: [] for doc in children.values()}},
                        "compile": {"compiled": True, "needs_compile": False, "violation_count": 0}},
            "components": components, "nets": dict(sorted(nets.items())),
            "classes": {"schematic_net_classes": [], "schematic_component_classes": [], "pcb": []},
            "board": {"differential_pairs": []}, "bom": []}
