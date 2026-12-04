#!/usr/bin/env python3
"""Normalize converted Altium schematic SVGs to editor-like cosmetic pens."""

from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET

from etch_for_altium.managed_bridge import _normalize_schematic_cosmetic_strokes


POLICY = "Altium effective EMF pen width at natural size; non-scaling in SVG viewport"


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def normalize(directory: Path) -> dict[str, dict]:
    records: dict[str, dict] = {}
    ET.register_namespace("", "http://www.w3.org/2000/svg")
    ET.register_namespace("xlink", "http://www.w3.org/1999/xlink")
    for path in sorted(directory.glob("*.svg")):
        tree = ET.parse(path)
        root = tree.getroot()
        changed = _normalize_schematic_cosmetic_strokes(root)
        if changed:
            tree.write(path, encoding="utf-8", xml_declaration=True)
        count = sum(item.get("vector-effect") == "non-scaling-stroke" for item in root.iter())
        records[path.stem] = {
            "path": str(path), "sha256": sha256(path), "bytes": path.stat().st_size,
            "cosmetic_stroke_count": count, "changed_stroke_count": changed,
            "stroke_policy": POLICY,
        }
    return records


def refresh_report(path: Path, records: dict[str, dict]) -> None:
    report = json.loads(path.read_text(encoding="utf-8-sig"))
    missing = []
    for vector in report.get("vectors") or []:
        key = f'{vector.get("name")}--part-{vector.get("part")}--2d'
        record = records.get(key)
        if record is None:
            missing.append(key)
            continue
        svg = vector.get("svg") or {}
        svg.update({name: record[name] for name in (
            "path", "sha256", "bytes", "cosmetic_stroke_count", "stroke_policy")})
        vector["svg"] = svg
        emf = Path(record["path"]).with_suffix(".emf")
        if emf.is_file():
            vector["local_emf_path"] = str(emf)
    if missing:
        raise ValueError(f"vector report references {len(missing)} SVGs absent from {next(iter(records.values()), {}).get('path', 'directory')}: {missing[:5]}")
    by_name = {Path(item.get("path", "").replace("\\", "/")).stem: item
               for item in report.get("svg") or []}
    for key, record in records.items():
        item = by_name.get(key)
        if item is not None:
            item.update({name: record[name] for name in (
                "path", "sha256", "bytes", "cosmetic_stroke_count", "stroke_policy")})
    report["cosmetic_stroke_count"] = sum(item["cosmetic_stroke_count"] for item in records.values())
    report["stroke_policy"] = POLICY
    path.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    records = normalize(args.directory)
    if not records:
        raise SystemExit(f"no schematic SVGs found in {args.directory}")
    if args.report:
        refresh_report(args.report, records)
    print(json.dumps({
        "status": "passed", "svg_count": len(records),
        "changed_svg_count": sum(item["changed_stroke_count"] > 0 for item in records.values()),
        "cosmetic_stroke_count": sum(item["cosmetic_stroke_count"] for item in records.values()),
        "stroke_policy": POLICY,
    }, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
