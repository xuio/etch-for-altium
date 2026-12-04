#!/usr/bin/env python3
"""Plan or apply exact duplicate PcbLib primitive consolidation."""

from __future__ import annotations

import argparse
from copy import deepcopy
import json
from pathlib import Path

from etch_for_altium.footprint_quality import exact_duplicate_primitive_groups
from etch_for_altium.library_state import content_hash


SCHEMA = "org.etch.exact-duplicate-primitive-remediation-plan"
VERSION = "1.0.0"


def load(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def build_plan(bundle: dict, quality: dict) -> dict:
    if quality.get("bundle_hash") != bundle.get("content_hash"):
        raise ValueError("quality report is not bound to the desired bundle")
    findings = quality.get("findings", [])
    if not findings or any(row.get("check") != "exact_duplicate_primitive" for row in findings):
        raise ValueError("quality report must contain only exact-duplicate-primitive findings")
    expected = {(row["footprint"], row["primitive_hash"], int(row["count"]))
                for row in findings}
    resources = {resource["name"]: resource for resource in bundle.get("resources", [])}
    actual = set()
    mutations = []
    for name, resource in sorted(resources.items()):
        for group in exact_duplicate_primitive_groups(resource.get("spec", {}).get("primitives", [])):
            key = (name, group["primitive_hash"], group["count"])
            actual.add(key)
            mutations.append({
                "resource_address": resource["address"],
                "resource_name": name,
                "primitive_hash": group["primitive_hash"],
                "primitive_kind": group["kind"],
                "layer": group["layer"],
                "before_count": group["count"],
                "after_count": 1,
            })
    if actual != expected:
        raise ValueError(f"quality-report/duplicate mismatch: expected={expected} actual={actual}")
    if any(row["before_count"] != 2 for row in mutations):
        raise ValueError("only exact duplicate pairs are supported")
    plan = {
        "schema": SCHEMA,
        "version": VERSION,
        "status": "planned",
        "apply_status": "not_applied",
        "approval_required": True,
        "bindings": {
            "desired_bundle_hash": bundle["content_hash"],
            "quality_report_hash": quality["content_hash"],
            "quality_finding_count": len(findings),
        },
        "summary": {"resource_count": len(mutations), "primitive_deletion_count": len(mutations)},
        "mutations": mutations,
    }
    plan["plan_hash"] = content_hash(plan)
    return plan


def verify_plan(plan: dict) -> None:
    if plan.get("schema") != SCHEMA or plan.get("version") != VERSION:
        raise ValueError("unsupported duplicate-remediation plan schema/version")
    declared = plan.get("plan_hash")
    calculated = content_hash({key: value for key, value in plan.items() if key != "plan_hash"})
    if declared != calculated:
        raise ValueError("duplicate-remediation plan hash is invalid")
    if plan.get("apply_status") != "not_applied" or not plan.get("approval_required"):
        raise ValueError("duplicate-remediation plan is not approval gated")


def apply_plan(bundle: dict, plan: dict, approval_hash: str,
               operator_directive: str) -> tuple[dict, dict]:
    verify_plan(plan)
    if plan["plan_hash"] != approval_hash:
        raise ValueError("approval does not bind the exact duplicate-remediation plan")
    if not operator_directive.strip():
        raise ValueError("operator directive is required")
    if bundle.get("content_hash") != plan["bindings"]["desired_bundle_hash"]:
        raise ValueError("desired bundle does not match the plan binding")
    desired = deepcopy(bundle)
    resources = {resource["address"]: resource for resource in desired.get("resources", [])}
    for mutation in plan["mutations"]:
        resource = resources.get(mutation["resource_address"])
        if resource is None or resource.get("name") != mutation["resource_name"]:
            raise ValueError(f"remediation resource changed: {mutation['resource_address']}")
        primitives = resource["spec"]["primitives"]
        group = next((row for row in exact_duplicate_primitive_groups(primitives)
                      if row["primitive_hash"] == mutation["primitive_hash"]), None)
        if group is None or group["count"] != mutation["before_count"]:
            raise ValueError(f"duplicate target changed: {mutation['resource_address']}")
        del primitives[group["indices"][-1]]
        if any(row["primitive_hash"] == mutation["primitive_hash"]
               for row in exact_duplicate_primitive_groups(primitives)):
            raise ValueError(f"duplicate target remains: {mutation['resource_address']}")
    desired["content_hash"] = content_hash(
        {key: value for key, value in desired.items() if key != "content_hash"})
    receipt = {
        "schema": "org.etch.exact-duplicate-primitive-remediation-apply-receipt",
        "version": "1.0.0",
        "status": "applied-to-desired-ir",
        "operator_directive": operator_directive,
        "plan_hash": plan["plan_hash"],
        "before_bundle_hash": bundle["content_hash"],
        "after_bundle_hash": desired["content_hash"],
        "resource_count": len(plan["mutations"]),
        "primitive_deletion_count": len(plan["mutations"]),
    }
    receipt["content_hash"] = content_hash(receipt)
    return desired, receipt


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)
    plan_parser = subparsers.add_parser("plan")
    plan_parser.add_argument("--desired", type=Path, required=True)
    plan_parser.add_argument("--quality", type=Path, required=True)
    plan_parser.add_argument("--output", type=Path, required=True)
    apply_parser = subparsers.add_parser("apply")
    apply_parser.add_argument("--desired", type=Path, required=True)
    apply_parser.add_argument("--plan", type=Path, required=True)
    apply_parser.add_argument("--approval-hash", required=True)
    apply_parser.add_argument("--operator-directive", required=True)
    apply_parser.add_argument("--output", type=Path, required=True)
    apply_parser.add_argument("--receipt", type=Path, required=True)
    args = parser.parse_args()
    if args.command == "plan":
        result = build_plan(load(args.desired), load(args.quality))
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(result, indent=2, sort_keys=True) + "\n", encoding="utf-8")
        print(json.dumps({key: result[key] for key in ("status", "summary", "plan_hash")}, indent=2))
        return 0
    desired, receipt = apply_plan(
        load(args.desired), load(args.plan), args.approval_hash, args.operator_directive)
    args.output.write_text(json.dumps(desired, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    args.receipt.write_text(json.dumps(receipt, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(json.dumps(receipt, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
