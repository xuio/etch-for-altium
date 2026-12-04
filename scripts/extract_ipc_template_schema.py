#!/usr/bin/env python3
"""Extract the authoritative field schema from Altium IPC generator .xls templates."""
from __future__ import annotations

import argparse
import json
from pathlib import Path

import xlrd


def clean(value: object) -> str:
    return str(value).strip() if value is not None else ""


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("template_dir", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    packages = []
    for path in sorted(args.template_dir.glob("*.xls")):
        workbook = xlrd.open_workbook(path)
        data = workbook.sheet_by_name("Data")
        token = clean(data.cell_value(0, 0))
        headers = [clean(data.cell_value(1, column)) for column in range(data.ncols)]
        legends = []
        for sheet in workbook.sheets()[1:]:
            for row in range(1, sheet.nrows):
                values = [clean(sheet.cell_value(row, column)) for column in range(sheet.ncols)]
                if len(values) >= 5 and values[1]:
                    legends.append({
                        "section": sheet.name,
                        "names": [name.strip() for name in values[1].split(",")],
                        "required": values[2],
                        "format": values[3],
                        "description": values[4],
                    })
        packages.append({
            "token": token,
            "template": path.name,
            "fields": headers,
            "legends": legends,
        })
    result = {
        "schema": "org.etch.altium.ipc-template-schema",
        "version": "1.0.0",
        "source": "AD26 installed IPC Footprint Generator Templates/*.xls",
        "package_count": len(packages),
        "packages": packages,
    }
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
