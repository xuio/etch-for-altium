#!/usr/bin/env python3
from __future__ import annotations

"""Generate the complete promoted-surface manifest for the native upgrade gate."""

import argparse
import json
from pathlib import Path

from generate_api_surface import actions


def fixture(rows: list[dict[str, object]]) -> str:
    promoted = [row for row in rows if str(row["maturity"]).startswith("available")]
    document = {
        "schema": "org.etch.upgrade-gate-fixture",
        "version": "1.0.0",
        "actions": sorted(str(row["action"]) for row in promoted),
        "required_families": sorted({str(row["family"]) for row in promoted}),
        "candidate_contract": {
            "compiled_net_count": 2,
            "compiled_component_count": 1,
        },
    }
    return json.dumps(document, indent=2, sort_keys=True) + "\n"


def main() -> None:
    root = Path(__file__).resolve().parents[1]
    parser = argparse.ArgumentParser()
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--fingerprint", type=Path)
    args = parser.parse_args()
    content = fixture(actions(root / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs"))
    output = root / "config/upgrade-gate-fixture.json"
    if args.check:
        if not output.exists() or output.read_text(encoding="utf-8") != content:
            raise SystemExit(f"generated upgrade-gate fixture is stale: {output}")
    else:
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_text(content, encoding="utf-8")
    if args.fingerprint:
        fingerprint = json.loads(args.fingerprint.read_text(encoding="utf-8-sig"))
        if fingerprint.get("status") == "succeeded" and isinstance(fingerprint.get("result"), dict):
            fingerprint = fingerprint["result"]
        baseline = {
            "schema": "org.etch.upgrade-gate-baseline",
            "version": "1.0.0",
            "provider_fingerprint": fingerprint["content_hash"],
            "fingerprint": fingerprint,
        }
        baseline_path = root / "config/upgrade-gate-baseline.json"
        baseline_text = json.dumps(baseline, indent=2, sort_keys=True) + "\n"
        if args.check:
            if not baseline_path.exists() or baseline_path.read_text(encoding="utf-8") != baseline_text:
                raise SystemExit(f"generated upgrade-gate baseline is stale: {baseline_path}")
        else:
            baseline_path.write_text(baseline_text, encoding="utf-8")


if __name__ == "__main__":
    main()
