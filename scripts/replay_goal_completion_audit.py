#!/usr/bin/env python3
"""Re-evaluate historical library obligations on hash-bound native candidate state.

This does not replace the independent release gates. In particular, a passing
historical register audit says nothing about newly added BOM or DFM obligations.
"""

from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path

from etch_for_altium.footprint_quality import validate as validate_footprints
from etch_for_altium.library_obligations import validate as validate_obligations
from etch_for_altium.library_state import content_hash, load


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def assert_exact_specs(state: dict, desired: dict, kind: str) -> None:
    observed = {row["address"]: content_hash(row["spec"])
                for row in state.get("resources", [])}
    expected = {row["address"]: content_hash(row["spec"])
                for row in desired.get("resources", [])}
    if state.get("library_kind") != kind or desired.get("library_kind") != kind:
        raise ValueError(f"{kind}: wrong library kind")
    if observed != expected:
        missing = sorted(expected.keys() - observed.keys())
        extra = sorted(observed.keys() - expected.keys())
        changed = sorted(key for key in expected.keys() & observed.keys()
                         if expected[key] != observed[key])
        raise ValueError(f"{kind}: native state differs from desired: "
                         f"missing={missing[:5]}, extra={extra[:5]}, changed={changed[:5]}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-root", type=Path, required=True)
    parser.add_argument("--pcblib-state", type=Path, required=True)
    parser.add_argument("--schlib-state", type=Path, required=True)
    parser.add_argument("--pcblib-desired", type=Path, required=True)
    parser.add_argument("--schlib-desired", type=Path, required=True)
    parser.add_argument("--obligations", type=Path, required=True)
    parser.add_argument("--native-pose", type=Path, required=True)
    parser.add_argument("--pcblib", type=Path, required=True)
    parser.add_argument("--output-directory", type=Path, required=True)
    args = parser.parse_args()

    pcb_state, sch_state = load(args.pcblib_state), load(args.schlib_state)
    assert_exact_specs(pcb_state, load(args.pcblib_desired), "PcbLib")
    assert_exact_specs(sch_state, load(args.schlib_desired), "SchLib")
    pose = load(args.native_pose)
    native_hash = sha256(args.pcblib)
    if pose.get("source_sha256") != native_hash or pose.get("failed_count") != 0:
        raise ValueError("native pose is not a clean receipt for the exact PcbLib")

    footprint = validate_footprints(pcb_state, args.source_root)
    audit = validate_obligations(
        load(args.obligations), pcb_state, sch_state, footprint, pose,
        args.source_root,
    )
    args.output_directory.mkdir(parents=True, exist_ok=True)
    for name, report in (("footprint-quality.json", footprint),
                         ("goal-completion-audit.json", audit)):
        (args.output_directory / name).write_text(
            json.dumps(report, sort_keys=True, indent=2) + "\n", encoding="utf-8")
    summary = {
        "audit_status": audit["status"],
        "historical_obligations": audit["obligation_count"],
        "footprint_quality_status": footprint["status"],
        "native_pcblib_sha256": native_hash,
        "pcblib_state_sha256": sha256(args.pcblib_state),
        "schlib_state_sha256": sha256(args.schlib_state),
        "native_pose_sha256": sha256(args.native_pose),
        "audit_content_hash": audit["content_hash"],
    }
    print(json.dumps(summary, indent=2, sort_keys=True))
    return 0 if audit["status"] == "passed" else 2


if __name__ == "__main__":
    raise SystemExit(main())
