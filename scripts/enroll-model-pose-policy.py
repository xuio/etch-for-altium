#!/usr/bin/env python3
"""Enroll every modeled desired footprint in the native pose policy."""

from __future__ import annotations

import argparse
import json
from decimal import Decimal
from pathlib import Path

IU_PER_MM = Decimal("393700.7874015748031496062992")
RENAMES = {
    "BGA153P50_1300X1150X120": "BGA153P50_1300X1150X100",
    "SOT23-8P65_290X160X145": "SOT23-8P65_290X160X110",
    "SOT583-8P50_160X210X100": "SOT583-8P50_160X210X60",
    "SOIC8P127_525X590X200": "SOIC8P127_525X590X216",
}


def mm(value: object) -> str:
    return format(Decimal(str(value)) / IU_PER_MM, "f")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--desired", type=Path, required=True)
    parser.add_argument("--policy", type=Path, required=True)
    parser.add_argument("--baseline", required=True)
    args = parser.parse_args()
    desired = json.loads(args.desired.read_text(encoding="utf-8-sig"))
    policy = json.loads(args.policy.read_text(encoding="utf-8-sig"))
    entries = policy.setdefault("entries", {})
    modeled = 0
    for resource in sorted(desired.get("resources", []), key=lambda row: row["name"]):
        bodies = [row for row in resource.get("spec", {}).get("primitives", [])
                  if row.get("kind") == "component-body"]
        if not bodies:
            continue
        if len(bodies) != 1:
            raise SystemExit(f"{resource['name']}: expected exactly one body")
        modeled += 1
        name, body = resource["name"], bodies[0]
        # A moved footprint remains keyed by its source identity in this
        # policy.  Reuse that declaration instead of creating a duplicate row
        # under the release name on every enrollment refresh.
        entry_name = next(
            (key for key, value in entries.items() if value.get("release_name") == name),
            name,
        )
        row = entries.setdefault(entry_name, {
            "status": "identity-retained",
            "evidence": ("Transform enrolled from the hash-bound accepted v1.3 candidate; "
                         "v1.4 native readback, six-view renders, Z-seat and rotation gates "
                         "must independently reproduce it."),
        })
        row["asset_semantic_sha256"] = body["model_sha256"]
        row["model_rotation_deg"] = [str(value) for value in body["model_rotation"]]
        row["model_planar_rotation_deg"] = str(body.get("model_planar_rotation", "0"))
        row["origin_mm"] = [mm(value) for value in body.get("model_origin_internal", [0, 0])]
        row["model_dz_mm"] = mm(body.get("model_dz_internal", 0))
        row["standoff_height_mm"] = mm(body.get("standoff_height_internal", 0))
        row["baseline_desired_hash"] = args.baseline
        if entry_name in RENAMES:
            row["release_name"] = RENAMES[entry_name]
    desired_names = {row["name"] for row in desired.get("resources", [])}
    # Declared moves retain the source-name key so the compiler can consume the
    # reviewed transform while ``release_name`` identifies the native resource.
    # Treat either identity as live; otherwise every post-move enrollment run
    # incorrectly reports the governed source entry as stale.
    stale = sorted(
        name for name, row in entries.items()
        if name not in desired_names and row.get("release_name") not in desired_names
    )
    if stale:
        raise SystemExit(f"stale policy entries: {stale}")
    policy["version"] = "1.1.0"
    policy["coverage"] = {"modeled_bodies": modeled, "enrolled_bodies": len(entries),
                          "require_exact_native_census": True}
    args.policy.write_text(json.dumps(policy, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(json.dumps(policy["coverage"], sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
