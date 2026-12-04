#!/usr/bin/env python3
"""Create deterministic one-row IPC smoke fixtures for every installed template family."""
from __future__ import annotations

import argparse
import csv
import json
import re
from pathlib import Path


PIN_COUNTS = {
    "BGA": 16, "BQFP": 32, "CAN": 3, "CAN-FM": 8, "CFP": 16,
    "CQFP": 32, "DFN": 4, "DIP": 8, "DPAK": 3, "FM": 4,
    "LCC": 16, "LGA": 16, "PCY": 2, "PLCC": 16, "PQFN": 16,
    "QFP": 32, "QFN": 16, "QFN-2ROW": 16, "PSON": 8, "SIP": 4,
    "SODFL": 2, "SOF": 5, "SOIC": 8, "SOJ": 8, "SON": 8,
    "SOP": 8, "SOT143_343": 4, "SOT223": 4, "SOT23": 3,
    "SOT89": 3, "SOTFL": 3, "ZIP": 4,
}


ENUM_FIELDS = {"gridtype", "matrixtype", "pin1", "packagetype", "package type",
               "leadshape", "pinorder"}

PITCH_BY_FAMILY = {
    "BGA": 1.0, "BQFP": 0.8, "CFP": 1.27, "CQFP": 0.8,
    "Chip Array": 0.8, "DFN": 0.5, "DPAK": 2.54, "LCC": 1.27,
    "LGA": 1.0, "PLCC": 1.27, "PQFN": 0.65, "QFP": 0.8,
    "QFN": 0.5, "QFN-2ROW": 0.5, "PSON": 0.65, "SOIC": 1.27,
    "SOJ": 1.27, "SON": 0.65, "SOP": 1.27, "SOT143_343": 0.95,
    "SOT223": 2.3, "SOT23": 0.95, "SOT89": 1.5, "SOTFL": 0.95,
}

SINGLE_WIZARD_UNSUPPORTED = frozenset({"CAN", "CAN-FM", "DIP", "FM", "PCY", "SIP", "SOF", "ZIP"})
NATIVE_STEP_UNSUPPORTED = frozenset({"CAN", "CAN-FM", "DIP", "FM", "PCY", "SIP", "ZIP"})
BATCH_CSV_UNSUPPORTED = frozenset({"Chip Array", "SOF"})


def canonical(value: str) -> str:
    return "".join(character.casefold() for character in value if character.isalnum())


def smoke_value(token: str, name: str, slug: str, legend: dict | None = None) -> object:
    """Return conservative, internally consistent metric smoke geometry.

    These are GENERIC qualification values, never production package data.
    Their only purpose is proving that AD26 accepts every installed template
    contract and produces a readable library with a native 3D body.
    """
    lower = name.casefold()
    if name == "FootprintName":
        return f"CANARY_{slug.replace('-', '_')}"
    if name == "FootprintDescription":
        return f"GENERIC AD26 {token} automation canary; not for production use"
    if lower == "densitylevel":
        return "L"
    if lower == "drawingnote":
        return "GENERIC"
    if token == "MELF" and lower == "packagetype":
        return "R"  # resistor form has no conditionally required Cathode field
    if token == "BGA":
        if lower in {"d1ave", "e1ave"}:
            return 3.0  # four positions at 1.0 mm pitch
        if lower == "bnom":
            return 0.5
        if lower in {"dmin", "emin"}:
            return 5.0
        if lower in {"dmax", "emax"}:
            return 5.2
        if lower == "amax":
            return 1.5
    if token == "DFN" and lower in {"e", "e1", "e2"}:
        return 0.5
    if token == "SOF":
        if lower == "b1min":
            return 0.8
        if lower == "b1max":
            return 1.0
        if lower in {"l1min", "lpmin"}:
            return 0.8
        if lower in {"l1max", "lpmax"}:
            return 1.0
    if lower == "tabnumber":
        return "3"
    if lower == "largepinlocation":
        return "1"
    if lower == "pinorder" and (legend or {}).get("format", "").casefold() == "string":
        return "1,2,3,4" if token == "SOT143_343" else "1,2,3"
    if lower in ENUM_FIELDS:
        values = [value.strip() for value in (legend or {}).get("format", "").split(",") if value.strip()]
        if not values:
            raise ValueError(f"missing categorical format for {token}.{name}")
        return values[0]
    if lower in {"absentpins", "thermalpad", "customnote"}:
        return ""
    if lower == "pincount":
        return PIN_COUNTS.get(token, 8)
    if lower in {"rows", "columns", "pincountd", "pincounte"}:
        return 4
    if lower == "nmax":
        return 16
    if (legend or {}).get("format", "").casefold() == "integer":
        return 8
    if lower in {"alpha", "beta"}:
        return 45
    if lower.startswith("drillsize"):
        return 0.8
    if lower in {"pitch", "pitch1", "pitchd", "pitche"}:
        return PITCH_BY_FAMILY.get(token, 2.54)
    if lower == "rowspacing":
        return 0.8 if token == "QFN-2ROW" else 7.62
    if lower in {"x", "y"}:
        return 1.5
    if lower in {"maxheight", "amax"}:
        return 4.0
    if lower in {"standoffheight", "a1min", "a1max"}:
        return 0.2
    if lower == "amin":
        return 3.5
    if lower.endswith("min"):
        stem = lower[:-3]
        base = {
            "d": 10.0, "d1": 8.0, "e": 6.0, "e1": 4.0,
            "b": 0.4, "b1": 0.4, "b2": 0.4, "c": 0.2,
            "l": 3.0, "l1": 3.0, "l2": 1.0, "lp": 0.8,
            "h": 1.0, "h1": 1.0, "h2": 1.0, "n": 1.0,
            "q": 1.0, "s": 1.0, "s1": 1.0, "k": 1.0, "j": 1.0,
        }.get(stem, 1.0)
        return base
    if lower.endswith("max"):
        stem = lower[:-3]
        base = {
            "d": 10.5, "d1": 8.5, "e": 6.5, "e1": 4.5,
            "b": 0.5, "b1": 0.5, "b2": 0.5, "c": 0.3,
            "l": 3.5, "l1": 3.5, "l2": 1.2, "lp": 1.0,
            "h": 1.2, "h1": 1.2, "h2": 1.2, "n": 1.2,
            "q": 1.2, "s": 1.2, "s1": 1.2, "k": 1.2, "j": 1.2,
        }.get(stem, 1.2)
        return base
    return {
        "a": 7.0, "b": 11.0, "c": 7.62, "c1": 2.54, "c2": 2.54,
        "d": 10.5, "e": 6.5, "h1": 1.2, "j": 1.2, "k": 1.2,
        "l2": 1.2, "p": 2.54, "p1": 2.54, "q": 1.2,
        "r": 0.5, "r1": 10.5, "r2": 7.0, "r3": 0.5,
        "s": 1.2, "v1": 12.0, "v2": 8.0,
    }.get(lower, 1.0)


def required_fields(package: dict) -> list[str]:
    required = {"FootprintName"}
    # AD26's batch generator rejects a blank DensityLevel even in installed
    # template legends that fail to mark the column as required.
    if "DensityLevel" in package["fields"]:
        required.add("DensityLevel")
    conditional = {
        "CAN-FM": {"Cmin", "Cmax", "Alpha"},
        "CFP": {"Lmin", "Lmax"},
        # AD26 parses these nominally optional Real cells unconditionally.
        "DFN": {"Amin", "A1max", "e1", "e"},
        "PLCC": {"D2min", "D2max", "E2min", "E2max"},
        "SOF": {"B1min", "B1max", "cmin", "cmax", "L1min", "L1max"},
        "SOJ": {"E2min", "E2max", "Lmin", "Lmax"},
    }
    required.update(conditional.get(package["token"], set()))
    by_canonical = {canonical(field): field for field in package["fields"]}
    for legend in package["legends"]:
        if legend["required"].strip().casefold() == "yes":
            required.update(by_canonical[name] for value in legend["names"] if (name := canonical(value)) in by_canonical)
    return [field for field in package["fields"] if field in required]


def section_row(package: dict) -> list[str]:
    fields = package["fields"]
    row = [""] * len(fields)
    row[0] = package["token"]
    if len(row) > 1:
        row[1] = "Package Specifications"
    footprint_names = {
        name
        for legend in package["legends"]
        if "footprint" in legend["section"].casefold()
        for name in legend["names"]
    }
    indexes = [index for index, field in enumerate(fields) if field in footprint_names]
    if indexes:
        row[min(indexes)] = "Footprint Specifications"
    return row


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("schema", type=Path)
    parser.add_argument("output_dir", type=Path)
    args = parser.parse_args()
    schema = json.loads(args.schema.read_text(encoding="utf-8"))
    args.output_dir.mkdir(parents=True, exist_ok=True)
    manifest = []
    for package in schema["packages"]:
        token = package["token"]
        slug = re.sub(r"[^A-Za-z0-9]+", "-", token).strip("-").upper()
        path = args.output_dir / f"{slug}-canary.csv"
        fields = package["fields"]
        required = set(required_fields(package))
        legends = {canonical(name): legend for legend in package["legends"] for name in legend["names"]}
        with path.open("w", newline="", encoding="utf-8") as stream:
            writer = csv.writer(stream, lineterminator="\n")
            writer.writerow(section_row(package))
            writer.writerow(fields)
            writer.writerow([smoke_value(token, field, slug, legends.get(canonical(field))) if field in required else "" for field in fields])
        manifest.append({"token": token, "path": path.name, "field_count": len(fields),
                         "required_field_count": len(required),
                         "generation_path": "unsupported-single-wizard" if token in SINGLE_WIZARD_UNSUPPORTED else "single-wizard",
                         "native_3d_supported": True,
                         "native_step_supported": token not in NATIVE_STEP_UNSUPPORTED,
                         "batch_csv_supported": token not in BATCH_CSV_UNSUPPORTED,
                         "provenance": "GENERIC automation canary"})
    (args.output_dir / "manifest.json").write_text(
        json.dumps({"schema": "org.etch.altium.ipc-family-canaries", "version": "1.2.0", "families": manifest}, indent=2) + "\n",
        encoding="utf-8",
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
