#!/usr/bin/env python3
"""Build a deterministic alignment plan/report from a native inspection artifact."""

import argparse
import json
from pathlib import Path

from etch_for_altium.model_alignment import build_alignment_html, build_alignment_plan


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("inspection", type=Path)
    parser.add_argument("asset_directory", type=Path)
    parser.add_argument("output_directory", type=Path)
    parser.add_argument("--policies", type=Path)
    args = parser.parse_args()
    inspection = json.loads(args.inspection.read_text(encoding="utf-8-sig"))
    policies = json.loads(args.policies.read_text(encoding="utf-8-sig")) if args.policies else {}
    args.output_directory.mkdir(parents=True, exist_ok=True)
    plans = []
    for component in inspection.get("components", []):
        for model in component.get("models", []):
            asset = args.asset_directory / Path(str(model["exported_path"]).replace("\\", "/")).name
            contract = {
                "schema": "org.etch.altium-model-alignment-input",
                "source_path": inspection["path"], "source_sha256": inspection["source_sha256"],
                "footprint": component["footprint"], "pads": component.get("pads", []),
                "assembly_bounds_mm": component.get("assembly_bounds_mm"),
                "courtyard_bounds_mm": component.get("courtyard_bounds_mm"),
                "model": {"body_unique_id": model["body_unique_id"], "asset_path": str(asset),
                          "asset_sha256": model["exported_sha256"], "transform": model["transform"]},
                "policy": policies.get(component["footprint"], {}),
            }
            plans.append(build_alignment_plan(contract))
    result = {"schema": "org.etch.altium-model-alignment-plan-set", "version": "1.0.0",
              "source_path": inspection["path"], "source_sha256": inspection["source_sha256"],
              "plans": plans}
    plan_path = args.output_directory / "model-alignment-plans.json"
    plan_path.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    report = build_alignment_html(plans, args.output_directory / "model-alignment-review.html")
    print(json.dumps({"plan_path": str(plan_path), "report": report,
        "plan_count": len(plans), "dispositions": {
            value: sum(plan["disposition"] == value for plan in plans)
            for value in ("auto-applicable", "review-required", "blocked")}}, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
