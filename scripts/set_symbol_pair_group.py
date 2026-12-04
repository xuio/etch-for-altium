#!/usr/bin/env python3
"""Author Altium Pair Group IDs in a canonical SchLib desired bundle."""

from __future__ import annotations

import argparse
from pathlib import Path

from etch_for_altium.library_state import dump, load, validate_bundle


def set_pair_group(document: dict, symbol: str, pins: set[str], pair_group: str) -> dict:
    matches = [item for item in document.get("resources", [])
               if item.get("kind") == "symbol" and item.get("name") == symbol]
    if len(matches) != 1:
        raise ValueError(f"expected exactly one symbol {symbol!r}, found {len(matches)}")
    primitives = matches[0].get("spec", {}).get("primitives", [])
    selected = [item for item in primitives
                if item.get("kind") == "pin" and str(item.get("designator")) in pins]
    observed = {str(item.get("designator")) for item in selected}
    if observed != pins:
        raise ValueError(f"pin set mismatch: expected={sorted(pins)} observed={sorted(observed)}")
    for pin in selected:
        pin["swap_id_pair"] = pair_group
    derivation = {
        "kind": "derived-candidate-fixture",
        "operation": "set-symbol-pair-group",
        "symbol": symbol,
        "pins": sorted(pins),
        "pair_group": pair_group,
    }
    sources = document.setdefault("generator_sources", [])
    sources[:] = [item for item in sources
                  if not (item.get("operation") == "set-symbol-pair-group"
                          and item.get("symbol") == symbol)]
    sources.append(derivation)
    return document


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--symbol", required=True)
    parser.add_argument("--pins", required=True, help="Comma-separated pin designators")
    parser.add_argument("--pair-group", required=True)
    args = parser.parse_args()
    pins = {value.strip() for value in args.pins.split(",") if value.strip()}
    if not pins or not args.pair_group.strip():
        parser.error("--pins and --pair-group must be non-empty")
    desired = set_pair_group(load(args.input), args.symbol, pins, args.pair_group)
    result = dump(args.output, desired)
    validation = validate_bundle(result, require_complete=True)
    if not validation["valid"]:
        raise ValueError(f"invalid desired bundle: {validation['errors']}")
    print(result["content_hash"])
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
