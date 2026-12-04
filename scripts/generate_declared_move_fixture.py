#!/usr/bin/env python3
from __future__ import annotations

"""Generate the provider-independent M-T1 declared-move compatibility fixture."""

import argparse
import json
from pathlib import Path

from etch_for_altium.declared_moves import CAPABILITIES, plan, stamp
from etch_for_altium.design_merkle import qualified_hash


def write(path: Path, value: dict) -> None:
    path.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--provider-fingerprint", required=True)
    parser.add_argument("--output-directory", type=Path, required=True)
    args = parser.parse_args()
    output = args.output_directory
    output.mkdir(parents=True, exist_ok=True)
    payload_hash = qualified_hash({"fixture": "m-t1", "semantic": "unchanged"})
    before_rows: list[dict] = []
    after_rows: list[dict] = []
    declarations: list[dict] = []
    wall_before_rows: list[dict] = []
    wall_after_rows: list[dict] = []
    wall_declarations: list[dict] = []
    bindings: list[dict] = []
    for index, (kind, capability) in enumerate(sorted(CAPABILITIES.items())):
        if not capability[0]:
            source = f"{kind}/fixture-{index}"
            target = f"{kind}/fixture-renamed-{index}"
            stable = f"native:{kind}:fixture-{index}"
            wall_before_rows.append({"address": source, "resource_kind": kind, "native_name": f"OLD_{index}",
                                     "stable_identity": stable, "semantic_payload_hash": payload_hash})
            wall_after_rows.append({"address": target, "resource_kind": kind, "native_name": f"NEW_{index}",
                                    "stable_identity": stable, "semantic_payload_hash": payload_hash})
            wall_declarations.append({"id": f"move-{kind}", "resource_kind": kind, "from_address": source,
                                      "to_address": target, "from_name": f"OLD_{index}", "to_name": f"NEW_{index}",
                                      "stable_identity": stable})
            continue
        source = f"{kind}/fixture-{index}"
        target = f"{kind}/fixture-renamed-{index}" if capability[1] else source
        stable = f"native:{kind}:fixture-{index}"
        before_rows.append({"address": source, "resource_kind": kind, "native_name": f"OLD_{index}",
                            "stable_identity": stable, "semantic_payload_hash": payload_hash})
        after_rows.append({"address": target, "resource_kind": kind, "native_name": f"NEW_{index}",
                           "stable_identity": stable, "semantic_payload_hash": payload_hash})
        declarations.append({"id": f"move-{kind}", "resource_kind": kind, "from_address": source,
                             "to_address": target, "from_name": f"OLD_{index}", "to_name": f"NEW_{index}",
                             "stable_identity": stable})
        for surface in ("history", "blessing-ledger", "receipt", "cache"):
            bindings.append({"surface": surface, "stable_identity": stable, "resource_address": source,
                             "native_name": f"OLD_{index}",
                             "binding_hash": qualified_hash({"surface": surface, "stable_identity": stable})})
    before = stamp({"schema": "org.etch.resource-catalog", "version": "2.0.0",
                    "provider_fingerprint": args.provider_fingerprint, "resources": before_rows})
    after = stamp({"schema": "org.etch.resource-catalog", "version": "2.0.0",
                   "provider_fingerprint": args.provider_fingerprint, "resources": after_rows})
    moves = stamp({"schema": "org.etch.declared-move-set", "version": "2.0.0",
                   "provider_fingerprint": args.provider_fingerprint,
                   "observed_root": before["content_hash"], "desired_root": after["content_hash"],
                   "moves": declarations})
    expected_plan = plan(before, after, moves)
    state = stamp({"schema": "org.etch.resource-continuity-state", "version": "2.0.0",
                   "bindings": bindings, "lineage": []})
    wall_before = stamp({"schema": "org.etch.resource-catalog", "version": "2.0.0",
                         "provider_fingerprint": args.provider_fingerprint, "resources": wall_before_rows})
    wall_after = stamp({"schema": "org.etch.resource-catalog", "version": "2.0.0",
                        "provider_fingerprint": args.provider_fingerprint, "resources": wall_after_rows})
    wall_moves = stamp({"schema": "org.etch.declared-move-set", "version": "2.0.0",
                        "provider_fingerprint": args.provider_fingerprint,
                        "observed_root": wall_before["content_hash"], "desired_root": wall_after["content_hash"],
                        "moves": wall_declarations})
    wall_plan = plan(wall_before, wall_after, wall_moves)
    for name, value in (("observed", before), ("desired", after), ("moves", moves),
                        ("expected-plan", expected_plan), ("continuity", state)):
        write(output / f"{name}.json", value)
    for name, value in (("walls-observed", wall_before), ("walls-desired", wall_after),
                        ("walls-moves", wall_moves), ("walls-expected-plan", wall_plan)):
        write(output / f"{name}.json", value)


if __name__ == "__main__":
    main()
