#!/usr/bin/env python3
"""Apply an explicitly approved minimum-silk plan to a desired PcbLib bundle."""

from __future__ import annotations

import argparse
from collections import defaultdict
from copy import deepcopy
import json
from pathlib import Path

from etch_for_altium.library_state import content_hash


SCHEMA = "org.etch.minimum-silk-remediation-plan"
VERSION = "1.1.0"


def load(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def verify_plan(plan: dict) -> None:
    if plan.get("schema") != SCHEMA or plan.get("version") != VERSION:
        raise ValueError("unsupported remediation plan schema/version")
    declared = plan.get("plan_hash")
    calculated = content_hash({key: value for key, value in plan.items() if key != "plan_hash"})
    if not declared or declared != calculated:
        raise ValueError("remediation plan hash is invalid")
    if plan.get("apply_status") != "not_applied" or not plan.get("approval_required"):
        raise ValueError("remediation plan is not an unapplied approval-gated plan")


def materialize_plan(bundle: dict, plan: dict) -> dict:
    """Return the exact hypothetical after-state without writing or approving it."""
    verify_plan(plan)
    if bundle.get("content_hash") != plan.get("bindings", {}).get("desired_bundle_hash"):
        raise ValueError("desired bundle does not match the plan binding")

    desired = deepcopy(bundle)
    resources = {resource["address"]: resource for resource in desired.get("resources", [])}
    mutations = plan.get("mutations", [])
    applied: list[dict] = []
    seen: defaultdict[tuple[str, str], int] = defaultdict(int)
    targets = {
        (row["resource_address"], row["before_primitive_hash"], row["before_hash_occurrence"]): row
        for row in mutations
    }
    if len(targets) != len(mutations):
        raise ValueError("remediation plan contains duplicate primitive targets")

    for address, resource in sorted(resources.items()):
        for primitive in resource.get("spec", {}).get("primitives", []):
            anchor = content_hash(primitive)
            occurrence_key = (address, anchor)
            occurrence = seen[occurrence_key]
            seen[occurrence_key] += 1
            row = targets.get((address, anchor, occurrence))
            if row is None:
                continue
            if resource.get("name") != row["resource_name"]:
                raise ValueError(f"{address}: resource name changed")
            if primitive.get("kind") != row["primitive_kind"] or primitive.get("layer") != row["layer"]:
                raise ValueError(f"{address}: primitive kind/layer changed")
            if primitive.get("width_internal") != row["before_width_internal"]:
                raise ValueError(f"{address}: primitive width changed")
            primitive["width_internal"] = row["after_width_internal"]
            if row["primitive_kind"] == "arc":
                if primitive.get("radius_internal") != row.get("before_radius_internal"):
                    raise ValueError(f"{address}: primitive radius changed")
                if row.get("arc_role") not in {"ring", "solid-dot"}:
                    raise ValueError(f"{address}: unsupported arc role")
                primitive["radius_internal"] = row["after_radius_internal"]
            if content_hash(primitive) != row["after_primitive_hash"]:
                raise ValueError(f"{address}: after-state hash mismatch")
            applied.append(row)

    if len(applied) != len(mutations):
        applied_keys = {
            (row["resource_address"], row["before_primitive_hash"], row["before_hash_occurrence"])
            for row in applied
        }
        missing = sorted(set(targets) - applied_keys)
        raise ValueError(f"remediation plan targets missing from desired bundle: {missing[:10]}")

    desired["content_hash"] = content_hash(
        {key: value for key, value in desired.items() if key != "content_hash"})
    return desired


def apply_plan(bundle: dict, plan: dict, approval_hash: str,
               operator_directive: str) -> tuple[dict, dict]:
    verify_plan(plan)
    if approval_hash != plan["plan_hash"]:
        raise ValueError("approval does not bind the exact remediation plan hash")
    if not operator_directive.strip():
        raise ValueError("operator directive is required")
    desired = materialize_plan(bundle, plan)
    receipt = {
        "schema": "org.etch.minimum-silk-remediation-apply-receipt",
        "version": "1.0.0",
        "status": "applied-to-desired-ir",
        "operator_directive": operator_directive,
        "plan_hash": plan["plan_hash"],
        "before_bundle_hash": bundle["content_hash"],
        "after_bundle_hash": desired["content_hash"],
        "mutation_count": len(plan["mutations"]),
        "resource_count": len({row["resource_address"] for row in plan["mutations"]}),
    }
    receipt["content_hash"] = content_hash(receipt)
    return desired, receipt


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--desired", required=True, type=Path)
    parser.add_argument("--plan", required=True, type=Path)
    parser.add_argument("--approval-hash", required=True)
    parser.add_argument("--operator-directive", required=True)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--receipt", required=True, type=Path)
    args = parser.parse_args()
    desired, receipt = apply_plan(
        load(args.desired), load(args.plan), args.approval_hash, args.operator_directive)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.receipt.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(desired, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
                           encoding="utf-8")
    args.receipt.write_text(json.dumps(receipt, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
                            encoding="utf-8")
    print(json.dumps(receipt, indent=2, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
