#!/usr/bin/env python3
"""Prove a native library plan equals an approved minimum-silk IR delta."""

from __future__ import annotations

import argparse
from collections import Counter
import json
from pathlib import Path

from etch_for_altium.library_state import content_hash, property_changes, validate


def load(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def without_hash(document: dict, field: str) -> dict:
    return {key: value for key, value in document.items() if key != field}


def delta_rows(before: dict, after: dict) -> list[dict]:
    old = {resource["address"]: resource for resource in before["resources"]}
    new = {resource["address"]: resource for resource in after["resources"]}
    if set(old) != set(new):
        raise ValueError("desired resource set changed outside the remediation scope")
    rows = []
    for address in sorted(old):
        for change in property_changes(old[address]["spec"], new[address]["spec"]):
            rows.append({"address": address, **change})
    return rows


def row_key(row: dict) -> str:
    return json.dumps(row, ensure_ascii=False, sort_keys=True, separators=(",", ":"))


def verify(before: dict, after: dict, remediation: dict, native: dict) -> dict:
    if content_hash(without_hash(remediation, "plan_hash")) != remediation.get("plan_hash"):
        raise ValueError("approved remediation plan hash is invalid")
    native_validation = validate(native)
    if not native_validation["valid"]:
        raise ValueError(f"native plan is invalid: {native_validation['errors']}")
    if before.get("content_hash") != remediation["bindings"]["desired_bundle_hash"]:
        raise ValueError("before desired bundle is not the approved plan input")
    if native.get("desired_hash") != after.get("content_hash"):
        raise ValueError("native plan is not bound to the approved after-state")

    expected = delta_rows(before, after)
    allowed_paths = {"width_internal", "radius_internal"}
    if any(row["path"].rsplit("/", 1)[-1] not in allowed_paths for row in expected):
        raise ValueError("desired delta contains a non-silk-width/radius property")
    expected_addresses = {row["resource_address"] for row in remediation["mutations"]}
    if {row["address"] for row in expected} != expected_addresses:
        raise ValueError("desired delta resource set differs from approved remediation plan")

    actual = []
    changed_operations = []
    for operation in native["operations"]:
        if operation["action"] == "no-op":
            if operation["property_changes"]:
                raise ValueError("native no-op carries property changes")
            continue
        if operation["action"] != "update":
            raise ValueError(f"native plan contains unexpected action: {operation['action']}")
        changed_operations.append(operation)
        actual.extend({"address": operation["address"], **change}
                      for change in operation["property_changes"])

    missing = Counter(map(row_key, expected)) - Counter(map(row_key, actual))
    extra = Counter(map(row_key, actual)) - Counter(map(row_key, expected))
    if missing or extra:
        raise ValueError(
            f"native plan differs from approved desired delta: missing={list(missing)[:5]} extra={list(extra)[:5]}")
    if len(changed_operations) != remediation["summary"]["resource_count"]:
        raise ValueError("native changed-resource count differs from approved plan")

    receipt = {
        "schema": "org.etch.minimum-silk-native-plan-equivalence",
        "version": "1.0.0",
        "status": "passed",
        "approved_remediation_plan_hash": remediation["plan_hash"],
        "native_plan_hash": native["content_hash"],
        "before_desired_hash": before["content_hash"],
        "after_desired_hash": after["content_hash"],
        "resource_count": len(changed_operations),
        "property_change_count": len(actual),
        "width_change_count": sum(row["path"].endswith("/width_internal") for row in actual),
        "radius_change_count": sum(row["path"].endswith("/radius_internal") for row in actual),
        "missing_change_count": 0,
        "extra_change_count": 0,
        "authority": "independent Python desired-bundle leaf diff compared exactly with the opaque native .NET plan",
    }
    receipt["content_hash"] = content_hash(receipt)
    return receipt


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--before-desired", required=True, type=Path)
    parser.add_argument("--after-desired", required=True, type=Path)
    parser.add_argument("--remediation-plan", required=True, type=Path)
    parser.add_argument("--native-plan", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    receipt = verify(load(args.before_desired), load(args.after_desired),
                     load(args.remediation_plan), load(args.native_plan))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(receipt, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
                           encoding="utf-8")
    print(json.dumps(receipt, indent=2, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
