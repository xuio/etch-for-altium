#!/usr/bin/env python3
from __future__ import annotations

import argparse
import json
from pathlib import Path

from etch_for_altium.footprint_quality import validate
from etch_for_altium.library_state import load


def main() -> int:
    parser = argparse.ArgumentParser(description="Run deterministic full-corpus footprint IR gates")
    parser.add_argument("--bundle", type=Path, required=True)
    parser.add_argument("--source-root", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    report = validate(load(args.bundle), args.source_root)
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(report, sort_keys=True, indent=2)+"\n", encoding="utf-8")
    print(json.dumps({key: report[key] for key in (
        "status", "footprints", "expected_footprints", "check_counts", "content_hash"
    )}, indent=2))
    return 0 if report["status"] == "passed" else 2


if __name__ == "__main__":
    raise SystemExit(main())
