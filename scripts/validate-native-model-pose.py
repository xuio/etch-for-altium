#!/usr/bin/env python3
from __future__ import annotations

import argparse
import json
from pathlib import Path

from etch_for_altium.footprint_quality import validate_native_model_pose


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--render-directory", required=True, type=Path)
    parser.add_argument("--policy", required=True, type=Path)
    parser.add_argument("--released-pcblib", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    report = validate_native_model_pose(args.render_directory, args.policy, released_pcblib=args.released_pcblib)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2)+"\n", encoding="utf-8")
    print(json.dumps({"status": report["status"], "footprints": report["footprints"],
                      "findings": len(report["findings"]),
                      "content_hash": report["content_hash"]}))
    return 0 if report["status"] == "passed" else 1


if __name__ == "__main__":
    raise SystemExit(main())
