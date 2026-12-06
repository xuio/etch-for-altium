"""Stamp the release plugin zip's sha256 into the wheel's package data (release workflow and maintainers only).

    python scripts/stamp_release_pin.py --zip dist/etch-plugin-<version>.zip

Writes ``src/etch_for_altium/release-pin.json``; build the wheel afterwards. ``etch setup --plugin-zip`` then accepts
only that exact zip without --sha256 (etch_setup.release_pin / verify_package). Refuses a zip of another etch version
and a zip whose binaries carry the test-only approval channel. ``--check`` verifies an existing stamp instead.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PIN = ROOT / "src" / "etch_for_altium" / "release-pin.json"
SCHEMA = "org.etch.release-pin/1"
# The oldest supported Altium, which every release compiles against (read from source: this script needs no install).
ALTIUM_COMPILE_TARGET = re.search(r'(?m)^ALTIUM_COMPILE_TARGET = "([^"]+)"',
                                  (ROOT / "src" / "etch_for_altium" / "etch_product.py").read_text(encoding="utf-8")).group(1)


def project_version(root: Path = ROOT) -> str:
    match = re.search(r'(?m)^version\s*=\s*"([^"]+)"', (root / "pyproject.toml").read_text(encoding="utf-8"))
    if not match:
        raise SystemExit("stamp_release_pin: no version in pyproject.toml")
    return match.group(1)


def pin_for(zip_path: Path, version: str) -> dict:
    data = zip_path.read_bytes()
    with zipfile.ZipFile(zip_path) as archive:
        manifest = json.loads(archive.read("etch-plugin.json"))
    if manifest.get("etch_version") != version:
        raise SystemExit(f"stamp_release_pin: {zip_path.name} is etch {manifest.get('etch_version')}, the wheel is {version}")
    if manifest.get("test_host_approvals") is not False or manifest.get("legacy_names") is not False:
        raise SystemExit(f"stamp_release_pin: {zip_path.name} does not declare test_host_approvals=false and legacy_names=false; package it "
                         "with `etch plugin package --release` from a -Release build")
    if manifest.get("altium_compiled_against") != ALTIUM_COMPILE_TARGET:
        raise SystemExit(f"stamp_release_pin: {zip_path.name} was compiled against Altium "
                         f"{manifest.get('altium_compiled_against') or 'unknown'}, not the pinned {ALTIUM_COMPILE_TARGET} "
                         "reference set; rebuild with build-plugin.ps1 -Release -AltiumRefs <folder>")
    return {"schema": SCHEMA, "etch_version": version, "plugin_zip": zip_path.name,
            "sha256": hashlib.sha256(data).hexdigest()}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--zip", required=True, type=Path, help="the release plugin zip (etch plugin package --release)")
    parser.add_argument("--out", type=Path, default=PIN)
    parser.add_argument("--check", action="store_true", help="verify the existing stamp matches the zip")
    args = parser.parse_args(argv)
    pin = pin_for(args.zip, project_version())
    if args.check:
        current = json.loads(args.out.read_text(encoding="utf-8")) if args.out.is_file() else None
        if current != pin:
            print(f"stamp_release_pin: {args.out} does not match {args.zip.name}", file=sys.stderr)
            return 1
    else:
        args.out.write_text(json.dumps(pin, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(json.dumps(pin, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
