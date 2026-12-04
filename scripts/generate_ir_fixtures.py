#!/usr/bin/env python3
"""Regenerate deterministic footprint-IR golden fixtures."""

from __future__ import annotations

import hashlib
from pathlib import Path
import sys


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))

from etch_for_altium.ecad_ir import dump  # noqa: E402


STEP = """ISO-10303-21;
HEADER;
FILE_DESCRIPTION(('ECAD IR VALIDATOR FIXTURE - NOT A PRODUCTION MODEL'),'2;1');
FILE_NAME('fixture-only.step','2026-08-12T00:00:00',('etch'),('etch'),'','','');
FILE_SCHEMA(('CONFIG_CONTROL_DESIGN'));
ENDSEC;
DATA;
ENDSEC;
END-ISO-10303-21;
"""


def padstack(identifier: str, width: int, height: int, *, circle=False, hole=0) -> dict:
    copper = ({"kind": "circle", "diameter_nm": width} if circle else
              {"kind": "rect", "size_nm": [width, height]})
    return {"id": identifier, "copper": copper,
            "drill": {"diameter_nm": hole, "plated": True} if hole else None,
            "solder_mask": {"mode": "manual", "value_nm": 50_000},
            "paste_mask": {"mode": "manual", "value_nm": 0 if not hole else -width // 2}}


def pad(identifier: str, designator: str, stack: str, x: int, y: int,
        *, rotation=0, multilayer=False) -> dict:
    return {"id": identifier, "type": "pad", "designator": designator,
            "padstack_id": stack, "at_nm": [x, y], "rotation_udeg": rotation,
            "layer": "copper.multilayer" if multilayer else "copper.top"}


def line(identifier: str, layer: str, x1: int, y1: int, x2: int, y2: int,
         width: int = 100_000) -> dict:
    return {"id": identifier, "type": "line", "start_nm": [x1, y1],
            "end_nm": [x2, y2], "width_nm": width, "layer": layer}


def base(identifier: str, name: str, description: str, expected: int,
         body_bounds: list[int], courtyard: list[int]) -> dict:
    citation = "fixture-source"
    return {
        "schema": "org.etch.footprint", "version": "0.2.0",
        "id": identifier, "name": name, "description": description,
        "units": "nm", "angle_units": "udeg", "origin_nm": [0, 0],
        "coordinate_system": {"x_positive": "right", "y_positive": "up",
                              "rotation_positive": "counterclockwise", "component_side": "top"},
        "citations": [{"id": citation, "title": "Synthetic format-validation fixture",
                       "source_uri": f"urn:etch:fixture:{identifier}",
                       "retrieved_utc": "2026-08-12T00:00:00Z"}],
        "provenance": [{"id": "fixture-provenance", "classification": "generic",
                        "scope": "All dimensions", "citation_ids": [citation],
                        "note": "Golden automation fixture only; not approved production land data."}],
        "assets": [], "padstacks": [], "primitives": [], "bodies": [],
        "rules": {"min_silkscreen_to_copper_nm": 150_000},
        "invariants": {"expected_pad_count": expected, "pin1_designator": "1",
                       "body_bounds_nm": body_bounds, "courtyard_bounds_nm": courtyard},
    }


def courtyard(doc: dict) -> None:
    left, bottom, right, top = doc["invariants"]["courtyard_bounds_nm"]
    doc["primitives"].extend([
        line("courtyard-bottom", "courtyard.top", left, bottom, right, bottom, 50_000),
        line("courtyard-left", "courtyard.top", left, bottom, left, top, 50_000),
        line("courtyard-right", "courtyard.top", right, bottom, right, top, 50_000),
        line("courtyard-top", "courtyard.top", left, top, right, top, 50_000),
    ])


def passive() -> dict:
    doc = base("chip-0201", "C-0201-IR-GOLDEN", "0201 chip-passive IR fixture", 2,
               [-300_000, -150_000, 300_000, 150_000], [-650_000, -400_000, 650_000, 400_000])
    doc["padstacks"] = [padstack("terminal", 300_000, 300_000)]
    doc["primitives"] += [pad("pad-1", "1", "terminal", -300_000, 0),
                           pad("pad-2", "2", "terminal", 300_000, 0)]
    courtyard(doc); return doc


def qfn68() -> dict:
    doc = base("qfn68-ep", "QFN68-IR-GOLDEN", "68-lead QFN plus exposed-pad IR fixture", 69,
               [-3_500_000, -3_500_000, 3_500_000, 3_500_000],
               [-4_250_000, -4_250_000, 4_250_000, 4_250_000])
    doc["padstacks"] = [padstack("lead", 200_000, 800_000),
                        padstack("exposed", 5_600_000, 5_600_000)]
    number = 1
    for side in range(4):
        for offset in range(17):
            coordinate = (offset - 8) * 350_000
            if side == 0: x, y, rotation = -3_650_000, coordinate, 90_000_000
            elif side == 1: x, y, rotation = coordinate, 3_650_000, 0
            elif side == 2: x, y, rotation = 3_650_000, -coordinate, 90_000_000
            else: x, y, rotation = -coordinate, -3_650_000, 0
            doc["primitives"].append(pad(f"lead-{number:02d}", str(number), "lead", x, y,
                                         rotation=rotation)); number += 1
    doc["primitives"].append(pad("exposed-pad", "69", "exposed", 0, 0))
    courtyard(doc); return doc


def wlcsp20() -> dict:
    doc = base("wlcsp20", "WLCSP20-IR-GOLDEN", "4 by 5 WLCSP array IR fixture", 20,
               [-800_000, -1_000_000, 800_000, 1_000_000],
               [-1_200_000, -1_400_000, 1_200_000, 1_400_000])
    doc["padstacks"] = [padstack("ball", 240_000, 240_000, circle=True)]
    designator = 1
    for row in range(5):
        for column in range(4):
            doc["primitives"].append(pad(f"ball-{designator:02d}", str(designator), "ball",
                                         (column * 2 - 3) * 200_000,
                                         (4 - row * 2) * 200_000)); designator += 1
    courtyard(doc); return doc


def fcbga1088() -> dict:
    doc = base("fcbga1088", "FCBGA1088-IR-GOLDEN", "32 by 34 FCBGA array IR fixture", 1088,
               [-11_500_000, -11_500_000, 11_500_000, 11_500_000],
               [-12_000_000, -12_000_000, 12_000_000, 12_000_000])
    doc["padstacks"] = [padstack("ball", 350_000, 350_000, circle=True)]
    letters = [c for c in "ABCDEFGHJKLMNPRTUVWY"]
    rows = letters + ["A" + c for c in "ABCDEFGHJKLM"]
    assert len(rows) == 32
    index = 1
    for row_number, row in enumerate(rows):
        for column in range(1, 35):
            designator = f"{row}{column}"
            doc["primitives"].append(pad(f"ball-{index:04d}", designator, "ball",
                                         (column * 2 - 35) * 325_000,
                                         (31 - row_number * 2) * 325_000)); index += 1
    doc["invariants"]["pin1_designator"] = "A1"
    courtyard(doc); return doc


def radial_capacitor() -> dict:
    doc = base("radial-cap", "CAPPRD-IR-GOLDEN", "Radial polarized THT capacitor IR fixture", 2,
               [-4_000_000, -4_000_000, 4_000_000, 4_000_000],
               [-4_500_000, -4_500_000, 4_500_000, 4_500_000])
    doc["padstacks"] = [padstack("tht-round", 1_800_000, 1_800_000, circle=True, hole=900_000),
                        padstack("tht-pin1", 1_800_000, 1_800_000, hole=900_000)]
    doc["primitives"] += [pad("pad-1", "1", "tht-pin1", -1_750_000, 0, multilayer=True),
                           pad("pad-2", "2", "tht-round", 1_750_000, 0, multilayer=True),
                           {"id": "body-circle", "type": "arc", "center_nm": [0, 0],
                            "radius_nm": 4_000_000, "start_udeg": 0, "sweep_udeg": 360_000_000,
                            "width_nm": 150_000, "layer": "silkscreen.top"}]
    courtyard(doc); return doc


def usb_c() -> dict:
    doc = base("usb-c-24", "USB-C-24-IR-GOLDEN", "USB-C receptacle SMT plus shield IR fixture", 28,
               [-4_500_000, -4_000_000, 4_500_000, 4_000_000],
               [-5_600_000, -5_000_000, 5_600_000, 5_000_000])
    doc["padstacks"] = [padstack("signal", 300_000, 1_200_000),
                        padstack("shield", 1_500_000, 2_000_000, hole=900_000)]
    for index in range(24):
        doc["primitives"].append(pad(f"signal-{index+1:02d}", str(index + 1), "signal",
                                     (index * 2 - 23) * 200_000, -3_700_000))
    for index, (x, y) in enumerate(((-4_800_000, -2_000_000), (4_800_000, -2_000_000),
                                     (-4_800_000, 2_000_000), (4_800_000, 2_000_000)), 25):
        doc["primitives"].append(pad(f"shield-{index}", str(index), "shield", x, y,
                                     multilayer=True))
    courtyard(doc); return doc


def df40() -> dict:
    doc = base("df40-100", "DF40-100-IR-GOLDEN", "100-contact mezzanine connector IR fixture", 100,
               [-10_000_000, -2_000_000, 10_000_000, 2_000_000],
               [-10_700_000, -2_700_000, 10_700_000, 2_700_000])
    doc["padstacks"] = [padstack("contact", 220_000, 800_000)]
    for column in range(50):
        for row in range(2):
            number = column * 2 + row + 1
            doc["primitives"].append(pad(f"contact-{number:03d}", str(number), "contact",
                                         (column * 2 - 49) * 200_000,
                                         -1_100_000 if row == 0 else 1_100_000))
    courtyard(doc); return doc


def main() -> None:
    output = ROOT / "fixtures" / "footprint-ir"
    assets = output / "assets"; assets.mkdir(parents=True, exist_ok=True)
    step = assets / "fixture-only.step"; step.write_text(STEP, encoding="ascii")
    digest = hashlib.sha256(step.read_bytes()).hexdigest()
    documents = [passive(), qfn68(), wlcsp20(), fcbga1088(), radial_capacitor(), usb_c(), df40()]
    # Exercise content-addressed 3D bindings without representing the header-only
    # STEP fixture as production geometry.
    documents[0]["assets"] = [{"id": "fixture-step", "kind": "step",
                                "path": "assets/fixture-only.step", "sha256": digest,
                                "source_uri": "urn:etch:fixture:header-only-step",
                                "license": "CC0-1.0"}]
    documents[0]["bodies"] = [{"id": "fixture-body", "asset_id": "fixture-step",
                                "at_nm": [0, 0, 0], "rotation_udeg": [0, 0, 0],
                                "color_rgba": [80, 80, 80, 255]}]
    for document in documents:
        dump(output / f"{document['id']}.json", document)
    print(f"generated {len(documents)} fixtures in {output}")


if __name__ == "__main__":
    main()
