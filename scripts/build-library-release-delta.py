#!/usr/bin/env python3
"""Build a compact, contribution-bound delta between two desired library releases."""

from __future__ import annotations

import argparse
import json
from collections import Counter, defaultdict
from pathlib import Path
from typing import Any

from etch_for_altium.library_state import content_hash, property_changes


SCHEMA = "org.etch.library-release-delta"
VERSION = "1.0.0"


def load(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def resources(bundle: dict[str, Any]) -> dict[str, dict[str, Any]]:
    return {item["address"]: item for item in bundle.get("resources", [])}


def resource_summary(resource: dict[str, Any] | None) -> dict[str, Any] | None:
    if resource is None:
        return None
    spec = resource.get("spec", {})
    primitives = spec.get("primitives", [])
    kinds = Counter(item.get("kind", "unknown") for item in primitives)
    summary: dict[str, Any] = {
        "primitive_count": len(primitives),
        "primitive_kinds": dict(sorted(kinds.items())),
    }
    if resource["address"].startswith("pcblib."):
        summary["layers"] = sorted({item.get("layer") for item in primitives if item.get("layer")})
        summary["pad_count"] = kinds.get("pad", 0)
        summary["body_count"] = kinds.get("component-body", 0)
    else:
        summary["part_count"] = spec.get("part_count")
        summary["pin_count"] = kinds.get("pin", 0)
        summary["implementation_count"] = len(spec.get("implementations", []))
        summary["parameter_count"] = kinds.get("parameter", 0)
    return summary


def contribution_view(item: dict[str, Any]) -> dict[str, Any]:
    keys = (
        "source", "source_kind", "mechanism", "source_row", "action", "annotation",
        "before_hash", "after_hash",
        "reference_spec_hash", "overlay_hash", "remediation_rule",
        "release_authority", "source_snapshot_sha8",
    )
    return {key: item[key] for key in keys if item.get(key) is not None}


def build_delta(
    base_pcb: dict[str, Any], base_sch: dict[str, Any],
    target_pcb: dict[str, Any], target_sch: dict[str, Any],
    compilation: dict[str, Any], base_label: str, target_label: str,
    source_commit: str,
    contribution_compilations: list[dict[str, Any]] | None = None,
    remediation_plans: list[dict[str, Any]] | None = None,
) -> dict[str, Any]:
    contribution_map: dict[str, list[dict[str, Any]]] = defaultdict(list)
    lineage_compilations = [compilation, *(contribution_compilations or [])]
    for lineage in lineage_compilations:
        for item in lineage.get("contributions", []):
            if item.get("changed") and item.get("resource"):
                view = contribution_view(item)
                # Atomic rename contributions describe the new resource as the
                # primary address, but also own deletion of the old address and
                # the model-name changes in every bound schematic symbol.
                # Index all declared sides so the release delta cannot mistake
                # a compiler-owned rename for unrelated churn.
                addresses = [item["resource"]]
                if item.get("previous_resource"):
                    addresses.append(item["previous_resource"])
                addresses.extend(item.get("bound_symbols", []))
                for address in addresses:
                    if view not in contribution_map[address]:
                        contribution_map[address].append(view)

    remediation_hashes: set[str] = set()
    for plan in remediation_plans or []:
        plan_hash = plan.get("plan_hash")
        if not isinstance(plan_hash, str) or not plan_hash.startswith("sha256:"):
            raise ValueError("remediation plan must carry a sha256 plan_hash")
        remediation_hashes.add(plan_hash)
        source = f"{plan.get('schema', 'approved-remediation-plan')}#{plan_hash}"
        summary = plan.get("summary", {})
        by_resource: Counter[str] = Counter()
        for mutation in plan.get("mutations", []):
            address = mutation.get("resource_address")
            if not isinstance(address, str) or not address:
                raise ValueError("remediation mutation is missing resource_address")
            by_resource[address] += 1
        for address, mutation_count in sorted(by_resource.items()):
            view = {
                "source": source,
                "source_kind": "approved-remediation-plan",
                "action": "update",
                "annotation": (
                    f"{mutation_count} hash-bound primitive mutations; "
                    f"plan resources={summary.get('resource_count', len(by_resource))}"
                ),
            }
            if view not in contribution_map[address]:
                contribution_map[address].append(view)

    changes: list[dict[str, Any]] = []
    unexplained: list[str] = []
    counts: Counter[str] = Counter()
    cause_counts: Counter[str] = Counter()
    for library, before_bundle, after_bundle in (
        ("pcblib", base_pcb, target_pcb), ("schlib", base_sch, target_sch),
    ):
        before = resources(before_bundle)
        after = resources(after_bundle)
        for address in sorted(set(before) | set(after)):
            old, new = before.get(address), after.get(address)
            old_hash = content_hash(old["spec"]) if old else None
            new_hash = content_hash(new["spec"]) if new else None
            if old_hash == new_hash:
                continue
            action = "created" if old is None else "deleted" if new is None else "updated"
            chain = contribution_map.get(address, [])
            if not chain:
                unexplained.append(address)
            counts[f"{library}.{action}"] += 1
            for item in chain:
                cause_counts[item.get("source", "unknown")] += 1
            resource = new or old
            fields = property_changes(None if old is None else old["spec"],
                                      None if new is None else new["spec"])
            for field in fields:
                field["attributions"] = [item.get("source") for item in chain
                                         if item.get("source")]
            changes.append({
                "address": address,
                "library": library,
                "name": resource["name"],
                "action": action,
                "before_spec_hash": old_hash,
                "after_spec_hash": new_hash,
                "before": resource_summary(old),
                "after": resource_summary(new),
                "field_changes": fields,
                "contribution_chain": chain,
            })

    report: dict[str, Any] = {
        "schema": SCHEMA,
        "version": VERSION,
        "status": "passed" if not unexplained else "failed",
        "comparison_contract": (
            "desired-state to desired-state; native hydration/default fields are excluded; "
            "every changed resource must bind at least one changed compiler contribution"
        ),
        "base_release": {
            "label": base_label,
            "pcblib_bundle_hash": content_hash(base_pcb),
            "schlib_bundle_hash": content_hash(base_sch),
        },
        "target_release": {
            "label": target_label,
            "source_commit": source_commit,
            "source_compilation_hash": compilation.get("content_hash"),
            "lineage_compilation_hashes": sorted({
                item.get("content_hash") for item in lineage_compilations if item.get("content_hash")
            }),
            "lineage_remediation_plan_hashes": sorted(remediation_hashes),
            "pcblib_bundle_hash": content_hash(target_pcb),
            "schlib_bundle_hash": content_hash(target_sch),
        },
        "summary": {
            "changed_resources": len(changes),
            "by_action": dict(sorted(counts.items())),
            "by_contribution_source": dict(sorted(cause_counts.items())),
            "unexplained_changes": len(unexplained),
        },
        "unexplained": unexplained,
        "changes": changes,
    }
    report["content_hash"] = content_hash(report)
    return report


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-pcblib", type=Path, required=True)
    parser.add_argument("--base-schlib", type=Path, required=True)
    parser.add_argument("--target-pcblib", type=Path, required=True)
    parser.add_argument("--target-schlib", type=Path, required=True)
    parser.add_argument("--source-compilation", type=Path, required=True)
    parser.add_argument(
        "--contribution-compilation", type=Path, action="append", default=[],
        help="Earlier first-apply compilation whose changed contributions establish delta lineage.",
    )
    parser.add_argument(
        "--remediation-plan", type=Path, action="append", default=[],
        help="Approved hash-bound remediation plan whose mutations establish delta lineage.",
    )
    parser.add_argument("--base-label", required=True)
    parser.add_argument("--target-label", required=True)
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    report = build_delta(
        load(args.base_pcblib), load(args.base_schlib),
        load(args.target_pcblib), load(args.target_schlib),
        load(args.source_compilation), args.base_label, args.target_label, args.source_commit,
        [load(path) for path in args.contribution_compilation],
        [load(path) for path in args.remediation_plan],
    )
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(json.dumps({key: value for key, value in report.items() if key not in {"changes"}}, indent=2))
    return 0 if report["status"] == "passed" else 1


if __name__ == "__main__":
    raise SystemExit(main())
