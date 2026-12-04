#!/usr/bin/env python3
"""Create an exact, read-only plan for minimum printable overlay widths."""

from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from copy import deepcopy
from decimal import Decimal, ROUND_HALF_UP
import json
from pathlib import Path

from etch_for_altium.library_state import content_hash


PM_PER_MM = Decimal("1000000000")
PM_PER_TCOORD = Decimal("2540")
SCHEMA = "org.etch.minimum-silk-remediation-plan"
VERSION = "1.1.0"
OVERLAY_LAYERS = {"TopOverlay", "BottomOverlay"}
KINDS = {"track", "arc"}


def mm_to_internal(value: str) -> int:
    result = Decimal(value) * PM_PER_MM / PM_PER_TCOORD
    return int(result.quantize(Decimal("1"), rounding=ROUND_HALF_UP))


def load(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def primitive_anchor(primitive: dict) -> str:
    return content_hash(primitive)


def arc_after_state(primitive: dict, minimum_internal: int) -> tuple[dict, str]:
    """Raise a full-circle marker while preserving its ring/dot construction."""
    after = deepcopy(primitive)
    width = int(primitive.get("width_internal", 0) or 0)
    radius = int(primitive.get("radius_internal", 0) or 0)
    if radius <= 0:
        raise ValueError("minimum-silk arc has no positive radius")
    if abs(width - radius) <= 1:
        role = "ring"
        after["width_internal"] = minimum_internal
        after["radius_internal"] = minimum_internal
    elif abs(width - 2 * radius) <= 1:
        role = "solid-dot"
        after["width_internal"] = minimum_internal
        after["radius_internal"] = (minimum_internal + 1) // 2
    else:
        raise ValueError(
            f"minimum-silk arc has unsupported width/radius relation: width={width} radius={radius}")
    return after, role


def build_plan(bundle: dict, quality: dict, minimum_mm: str) -> dict:
    minimum_internal = mm_to_internal(minimum_mm)
    if quality.get("bundle_hash") != bundle.get("content_hash"):
        raise ValueError("quality report is not bound to the desired bundle")
    findings = quality.get("findings", [])
    if not findings or any(row.get("check") != "minimum_printable_silkscreen" for row in findings):
        raise ValueError("quality report must contain only minimum-printable-silkscreen findings")

    expected = Counter(
        (row["footprint"], row["kind"], int(row["observed_width_internal"]))
        for row in findings
    )
    candidates: list[tuple[dict, dict]] = []
    actual = Counter()
    for resource in bundle.get("resources", []):
        if resource.get("kind") != "footprint":
            continue
        for primitive in resource.get("spec", {}).get("primitives", []):
            width = primitive.get("width_internal")
            if (
                primitive.get("kind") in KINDS
                and primitive.get("layer") in OVERLAY_LAYERS
                and primitive.get("enabled", True)
                and not primitive.get("keepout", False)
                and isinstance(width, int)
                and width < minimum_internal
            ):
                key = (resource["name"], primitive["kind"], width)
                actual[key] += 1
                candidates.append((resource, primitive))
    if actual != expected:
        missing = list((expected - actual).elements())
        extra = list((actual - expected).elements())
        raise ValueError(f"quality-report/candidate mismatch: missing={missing[:10]} extra={extra[:10]}")

    occurrences: defaultdict[str, int] = defaultdict(int)
    mutations = []
    for resource, primitive in sorted(
        candidates,
        key=lambda row: (
            row[0]["address"], row[1]["layer"], row[1]["kind"],
            primitive_anchor(row[1]),
        ),
    ):
        anchor = primitive_anchor(primitive)
        occurrence_key = resource["address"] + "\0" + anchor
        occurrence = occurrences[occurrence_key]
        occurrences[occurrence_key] += 1
        if primitive["kind"] == "arc":
            after, arc_role = arc_after_state(primitive, minimum_internal)
        else:
            after, arc_role = deepcopy(primitive), None
            after["width_internal"] = minimum_internal
        mutation = {
            "resource_address": resource["address"],
            "resource_name": resource["name"],
            "primitive_kind": primitive["kind"],
            "layer": primitive["layer"],
            "before_primitive_hash": anchor,
            "before_hash_occurrence": occurrence,
            "before_width_internal": primitive["width_internal"],
            "after_width_internal": minimum_internal,
            "after_primitive_hash": primitive_anchor(after),
        }
        if arc_role is not None:
            mutation.update({
                "arc_role": arc_role,
                "before_radius_internal": primitive["radius_internal"],
                "after_radius_internal": after["radius_internal"],
            })
        mutations.append(mutation)

    plan = {
        "schema": SCHEMA,
        "version": VERSION,
        "status": "planned",
        "apply_status": "not_applied",
        "approval_required": True,
        "scope": {
            "library_kind": bundle.get("library_kind"),
            "library_name": bundle.get("library_name"),
            "layers": sorted(OVERLAY_LAYERS),
            "primitive_kinds": sorted(KINDS),
            "minimum_line_width_mm": minimum_mm,
            "minimum_line_width_internal": minimum_internal,
        },
        "bindings": {
            "desired_bundle_hash": bundle["content_hash"],
            "quality_report_hash": quality.get("content_hash"),
            "quality_finding_count": len(findings),
        },
        "summary": {
            "resource_count": len({row["resource_address"] for row in mutations}),
            "mutation_count": len(mutations),
            "top_overlay_count": sum(row["layer"] == "TopOverlay" for row in mutations),
            "bottom_overlay_count": sum(row["layer"] == "BottomOverlay" for row in mutations),
            "ring_arc_count": sum(row.get("arc_role") == "ring" for row in mutations),
            "solid_dot_arc_count": sum(row.get("arc_role") == "solid-dot" for row in mutations),
        },
        "mutations": mutations,
    }
    plan["plan_hash"] = content_hash(plan)
    return plan


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--desired", required=True, type=Path)
    parser.add_argument("--quality-report", required=True, type=Path)
    parser.add_argument("--minimum-mm", default="0.15")
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    plan = build_plan(load(args.desired), load(args.quality_report), args.minimum_mm)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(plan, ensure_ascii=False, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(json.dumps({"status": "passed", "output": str(args.output), **plan["summary"], "plan_hash": plan["plan_hash"]}, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
