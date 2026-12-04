#!/usr/bin/env python3
"""Verify library symbol presentation directly against governed sources.

This is deliberately read-only.  The library source compiler is the sole
SchLib author; this independent projection replaces the retired legacy
``build_project_schlib.py`` writer as the release cross-check.
"""

from __future__ import annotations

import argparse
import csv
import json
from pathlib import Path

from etch_for_altium.library_state import content_hash, load
from etch_for_altium.symbol_presentation import presentation_pin_name


ELECTRICAL = {
    "eElectricInput": 0,
    "eElectricIO": 1,
    "eElectricOutput": 2,
    "eElectricOpenCollector": 3,
    "eElectricPassive": 4,
    "eElectricHiZ": 5,
    "eElectricOpenEmitter": 6,
    "eElectricPower": 7,
}


def rows(path: Path) -> list[dict[str, str]]:
    if not path.is_file():
        return []
    with path.open(encoding="utf-8-sig", newline="") as handle:
        return list(csv.DictReader(handle))


def text(row: dict[str, str], field: str) -> str:
    """Normalize sparse CSV trailing fields without weakening release checks."""
    return (row.get(field) or "").strip()


def verify(bundle: dict, source_root: Path) -> dict:
    layout_policy = json.loads(
        (source_root / "components" / "symbol-layout-policy.json").read_text(
            encoding="utf-8-sig"
        )
    )
    footprint_rows = rows(source_root / "components" / "footprints.csv")
    approved_footprints = {
        text(row, "output_name")
        for row in footprint_rows
        if text(row, "status").upper() == "APPROVED"
    }
    component_rows: list[dict[str, str]] = []
    for name in ("symbols.csv", "passive-components.csv", "exact-components.csv"):
        component_rows.extend(rows(source_root / "components" / name))
    # Independently reproduce the release binding projection.  READY rows in
    # library-map.csv supersede stale registry footprint names after a package
    # correction; omitting this projection made the verifier silently exclude
    # the corrected symbol while the compiler correctly retained it.
    release_footprints = {
        text(row, "symbol_name"): text(row, "footprint_name")
        for row in rows(source_root / "components" / "library-map.csv")
        if text(row, "source_status").upper() == "READY"
        and text(row, "symbol_name")
        and text(row, "footprint_name")
    }
    for row in component_rows:
        mapped = release_footprints.get(text(row, "symbol_name"))
        if mapped:
            row["footprint"] = mapped
    released = {
        row["symbol_name"].strip(): row
        for row in component_rows
        if text(row, "status").upper() == "APPROVED"
        and text(row, "footprint") in approved_footprints
    }
    resources = {resource["name"]: resource for resource in bundle.get("resources", [])}
    findings: list[dict] = []
    checked_pins = 0

    for symbol_name, manifest in sorted(released.items()):
        resource = resources.get(symbol_name)
        if resource is None:
            findings.append({"symbol": symbol_name, "finding": "released symbol missing"})
            continue
        primitives = resource.get("spec", {}).get("primitives", [])
        forbidden = [
            primitive for primitive in primitives
            if primitive.get("kind") == "parameter"
            and str(primitive.get("name", "")).strip().casefold() == "go-e part number"
        ]
        if forbidden:
            findings.append({"symbol": symbol_name, "finding": "legacy go-e parameter present"})
        designators = [
            primitive.get("value", "") for primitive in primitives
            if primitive.get("kind") == "designator"
        ]
        wanted_designator = manifest.get("designator", "").strip()
        if wanted_designator and designators != [wanted_designator]:
            findings.append({
                "symbol": symbol_name,
                "finding": "designator mismatch",
                "expected": [wanted_designator],
                "observed": designators,
            })
        pin_table = manifest.get("pin_table", "").strip()
        if not pin_table:
            continue
        source_pins = {
            row["pin_number"]: row for row in rows(source_root / "pins" / pin_table)
        }
        native_pins = {
            str(primitive.get("designator")): primitive
            for primitive in primitives if primitive.get("kind") == "pin"
        }
        if set(source_pins) != set(native_pins):
            findings.append({
                "symbol": symbol_name,
                "finding": "pin-designator set mismatch",
                "missing": sorted(set(source_pins) - set(native_pins)),
                "unexpected": sorted(set(native_pins) - set(source_pins)),
            })
            continue
        for designator, source in sorted(source_pins.items()):
            checked_pins += 1
            observed = native_pins[designator]
            expected_name = presentation_pin_name(symbol_name, source)
            if observed.get("name") != expected_name:
                findings.append({
                    "symbol": symbol_name, "pin": designator,
                    "finding": "visible pin-name mismatch",
                    "expected": expected_name, "observed": observed.get("name"),
                })
            expected_electrical = ELECTRICAL[source["electrical_type"]]
            if observed.get("electrical") != expected_electrical:
                findings.append({
                    "symbol": symbol_name, "pin": designator,
                    "finding": "electrical-type mismatch",
                    "expected": expected_electrical, "observed": observed.get("electrical"),
                })
            group_units = (
                layout_policy.get("symbols", {})
                .get(symbol_name, {})
                .get("group_units", {})
            )
            expected_part = int(group_units.get(source.get("group"), source.get("unit") or 1))
            if observed.get("part") != expected_part:
                findings.append({
                    "symbol": symbol_name, "pin": designator,
                    "finding": "symbol-part mismatch",
                    "expected": expected_part, "observed": observed.get("part"),
                })

    unexpected = sorted(set(resources) - set(released))
    if unexpected:
        findings.append({"finding": "unexpected released symbols", "symbols": unexpected})
    report = {
        "schema": "org.etch.symbol-presentation-verification",
        "version": "1.0.0",
        "status": "passed" if not findings else "failed",
        "bundle_content_hash": content_hash(bundle),
        "source_root": str(source_root),
        "symbols_checked": len(released),
        "pins_checked": checked_pins,
        "findings": findings,
    }
    report["content_hash"] = content_hash(report)
    return report


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--desired-ir", type=Path, required=True)
    parser.add_argument("--source-root", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    report = verify(load(args.desired_ir), args.source_root)
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(
        json.dumps(report, ensure_ascii=False, sort_keys=True, indent=2) + "\n",
        encoding="utf-8",
    )
    print(json.dumps({key: report[key] for key in (
        "status", "symbols_checked", "pins_checked", "content_hash"
    )}, indent=2))
    return 0 if report["status"] == "passed" else 2


if __name__ == "__main__":
    raise SystemExit(main())
