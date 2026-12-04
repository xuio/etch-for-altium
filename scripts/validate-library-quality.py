#!/usr/bin/env python3
"""Validate whole-library sheet fit and declarative traceability."""

from __future__ import annotations

import argparse
import json
from pathlib import Path

from etch_for_altium.library_quality import validate


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pcblib", required=True, type=Path)
    parser.add_argument("--schlib", required=True, type=Path)
    parser.add_argument("--source-root", required=True, type=Path)
    parser.add_argument("--source-compilation-report", type=Path)
    parser.add_argument("--report", required=True, type=Path)
    args = parser.parse_args()
    compilation = (json.loads(args.source_compilation_report.read_text(encoding="utf-8-sig"))
                   if args.source_compilation_report else None)
    result = validate(
        json.loads(args.pcblib.read_text(encoding="utf-8-sig")),
        json.loads(args.schlib.read_text(encoding="utf-8-sig")),
        args.source_root,
        compilation,
    )
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(result, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(json.dumps({key: value for key, value in result.items()
                      if key not in {"findings", "symbol_fit_census"}}, indent=2))
    return 0 if result["status"] == "passed" else 1


if __name__ == "__main__":
    raise SystemExit(main())
