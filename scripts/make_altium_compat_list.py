"""Build the maintainer known-good Altium list (``etch-altium-compat.json``, unsigned).

One entry per Altium build, for one etch version and one etch build (its Altium surface manifest):

    python scripts/make_altium_compat_list.py --etch-version 1.8.0 \\
        --surface-manifest <AltiumSurface.json or .json.gz> \\
        --receipt selftest-receipt.json \\
        --manual 26.10.1.5 "<Altium install>\\System" library,pcb \\
        --previous etch-altium-compat.json --out etch-altium-compat.json

- ``--receipt``: an ``etch upgrade check`` self-test receipt (``selftest-receipt.json``). The entry takes the Altium
  version and module hashes from its ``altium`` block, the families whose status is ``passed`` and the receipt's
  sha256. A receipt with ``qualification_basis: routes`` (etch after 1.8.0: a family passes only when its smoke case
  and every native write route case passed) also sets the entry's ``basis: routes``; entries without it are shown
  as "surface + smoke only".
- ``--manual VERSION SYSTEM_DIR FAMILIES``: an entry checked by hand. The module hashes are the sha256 of the files
  in that Altium ``System`` folder, the families a comma list, ``selftest_receipt_sha256`` is null.
- ``--surface-manifest`` (sha256 of the uncompressed JSON, as the plugin reports it) or ``--surface-sha256``: the
  built etch's Altium surface, the same value ``GET /v1/altium-compat`` reports as ``surface_sha256``. That is the
  worker's manifest (``Etch.Worker`` build output), not the plugin project's.
- ``--proven FAMILIES``: families the maintainers proved by hand on this build (comma list; only names in
  ``etch_upgrade_families.MAINTAINER_PROVEN``: harness-multiboard, variant-bom, multiboard, project-state,
  draftsman, operations, schematic-state, state, connectivity, pcb-state, system). They
  are added to every entry built in this run, and the entry records them with their documented limits under
  ``hand_proven``. A family whose proof names a live job (``proof_job``, e.g. system's sealed-approval script run) is
  refused until that job id is filled in; the entry then carries it.
- ``--previous``: the last published list. The new serial is one above its serial, and its entries for other
  etch versions or Altium builds are carried over (``--no-carry`` drops them). Without it the serial is 1.

Entries keep the command-line order. The output (JSON, two-space indent, sorted keys) is parsed back with etch's own
list parser and every entry is checked to produce a maintainer record for its build before the file is written.
Sign it afterwards with ``scripts/sign-altium-compat-list.sh`` (docs/ALTIUM-UPDATES.md).
"""
from __future__ import annotations

import argparse
import gzip
import hashlib
import json
import re
import sys
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
from etch_for_altium import etch_compat  # noqa: E402
from etch_for_altium.etch_upgrade_families import MAINTAINER_PROVEN  # noqa: E402

RECEIPT_SCHEMA = "org.etch.upgrade-selftest-receipt"
SURFACE_SCHEMA = "org.etch.altium-surface"
_SHA256 = re.compile(r"^[0-9a-f]{64}$")


class ListError(ValueError):
    pass


def _sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _check_sha(value: object, what: str) -> str:
    text = str(value or "").lower()
    if not _SHA256.match(text):
        raise ListError(f"{what} is not a sha256 hex digest: {value!r}")
    return text


def surface_from_manifest(path: Path) -> tuple[str, list[str]]:
    """(surface sha256, compiled-against module names) of a surface manifest (``.json`` or ``.json.gz``)."""
    data = path.read_bytes()
    if data[:2] == b"\x1f\x8b":
        data = gzip.decompress(data)
    doc = json.loads(data)
    if doc.get("schema") != SURFACE_SCHEMA or doc.get("version") != 1:
        raise ListError(f"{path} is not an {SURFACE_SCHEMA} version 1 document")
    modules = sorted((doc.get("compiled_against") or {}).get("modules_sha256") or {})
    return _sha256(data), modules


def entry_from_receipt(path: Path, etch_version: str) -> dict:
    raw = path.read_bytes()
    doc = json.loads(raw)
    if doc.get("schema") != RECEIPT_SCHEMA:
        raise ListError(f"{path} is not an {RECEIPT_SCHEMA} receipt")
    if doc.get("etch_version") != etch_version:
        raise ListError(f"{path} was written by etch {doc.get('etch_version')}, not {etch_version}")
    altium = doc.get("altium") or {}
    modules = altium.get("modules_sha256")
    if not altium.get("altium_version") or not isinstance(modules, dict) or not modules:
        raise ListError(f"{path} names no Altium build (altium.altium_version + altium.modules_sha256)")
    families = sorted(name for name, result in (doc.get("families") or {}).items()
                      if isinstance(result, dict) and result.get("status") == "passed")
    if not families:
        raise ListError(f"{path} has no passed family")
    entry = {"altium_version": str(altium["altium_version"]),
             "altium_modules_sha256": {str(k): _check_sha(v, f"{path} module {k}") for k, v in modules.items()},
             "families": families, "selftest_receipt_sha256": _sha256(raw)}
    if doc.get("qualification_basis") == "routes":
        entry["basis"] = "routes"          # every listed family passed its smoke case AND all its route cases
    return entry


def entry_from_system(version: str, system: Path, families: str, modules: list[str]) -> dict:
    if not modules:
        raise ListError("--manual needs the module names: give --surface-manifest, a --receipt or --previous")
    hashes = {}
    for name in modules:
        file = system / name
        if not file.is_file():
            raise ListError(f"{file} is missing (the Altium System folder of {version} must hold every module)")
        hashes[name] = _sha256(file.read_bytes())
    names = etch_compat.normal_families(families.split(","))
    return {"altium_version": version, "altium_modules_sha256": hashes, "families": names,
            "selftest_receipt_sha256": None}


def _key(entry: dict) -> tuple:
    return entry.get("etch_version"), entry.get("altium_version"), tuple(sorted((entry.get("altium_modules_sha256") or {}).items()))


def with_proven(entry: dict, proven: list[str]) -> dict:
    """``entry`` plus the hand-proven families (``--proven``) and their documented limits."""
    unknown = sorted(set(proven) - set(MAINTAINER_PROVEN))
    if unknown:
        raise ListError(f"--proven names {', '.join(unknown)}: only {', '.join(sorted(MAINTAINER_PROVEN))} have a "
                        "documented hand proof (etch_upgrade_families.MAINTAINER_PROVEN)")
    if not proven:
        return entry
    hand_proven = {}
    for name in sorted(set(proven)):
        proof = MAINTAINER_PROVEN[name]
        hand_proven[name] = {"routes": list(proof["routes"]), "limits": list(proof["limits"])}
        if "proof_job" in proof:
            job = proof["proof_job"]
            if not isinstance(job, str) or not job.strip():
                raise ListError(f"--proven {name}: its live proof job is not recorded yet "
                                f"(etch_upgrade_families.MAINTAINER_PROVEN['{name}']['proof_job'] is empty)")
            hand_proven[name]["proof_job"] = job.strip()
    return {**entry, "families": sorted(set(entry["families"]) | set(proven)), "hand_proven": hand_proven}


def build_list(*, etch_version: str, surface_sha256: str, sources: list[tuple], module_names: list[str] | None = None,
               previous: dict | None = None, carry: bool = True, issued_utc: str | None = None,
               proven: list[str] | None = None) -> dict:
    """The list document. ``sources`` = ``("receipt", path)`` / ``("manual", version, system_dir, families)``."""
    surface = _check_sha(surface_sha256, "the surface sha256")
    names = list(module_names or [])
    built = []
    for source in sources:
        if source[0] == "receipt":
            entry = entry_from_receipt(Path(source[1]), etch_version)
            names = names or sorted(entry["altium_modules_sha256"])
        else:
            if not names and previous:
                names = next((sorted(e["altium_modules_sha256"]) for e in previous.get("entries") or []
                              if isinstance(e, dict) and e.get("altium_modules_sha256")), [])
            entry = entry_from_system(source[1], Path(source[2]), source[3], names)
        built.append({"etch_version": etch_version, "etch_surface_sha256": surface, **with_proven(entry, proven or [])})
    if not built:
        raise ListError("give at least one --receipt or --manual entry")
    keys = [_key(entry) for entry in built]
    if len(set(keys)) != len(keys):
        raise ListError("two entries name the same etch version and Altium build")
    entries = list(built)
    if previous and carry:
        entries += [entry for entry in previous.get("entries") or [] if isinstance(entry, dict) and _key(entry) not in keys]
    serial = previous["serial"] + 1 if previous else 1
    issued = issued_utc or datetime.now(timezone.utc).strftime("%Y-%m-%dT00:00:00Z")
    return {"schema": etch_compat.LIST_SCHEMA, "version": 1, "serial": serial, "issued_utc": issued, "entries": entries}


def render(doc: dict) -> bytes:
    return (json.dumps(doc, indent=2, sort_keys=True) + "\n").encode("utf-8")


def check(data: bytes) -> dict:
    """Parse ``data`` with etch's list parser and check that every entry yields a maintainer record for its build."""
    doc = etch_compat.parse_list(data)
    sha = _sha256(data)
    for entry in doc["entries"]:
        summary = {"altium_version": entry["altium_version"], "modules_sha256": entry["altium_modules_sha256"],
                   "surface_sha256": entry["etch_surface_sha256"]}
        records = etch_compat.maintainer_records(doc, summary, sha, etch_version=entry["etch_version"])
        if not any(record["families"] == entry["families"] for record in records):
            raise ListError(f"entry etch {entry['etch_version']} / Altium {entry['altium_version']} yields no maintainer record")
    return doc


class _Source(argparse.Action):
    def __call__(self, parser, namespace, values, option_string=None):
        kind = "receipt" if option_string == "--receipt" else "manual"
        getattr(namespace, "sources").append((kind, *(values if isinstance(values, list) else [values])))


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.set_defaults(sources=[])
    parser.add_argument("--etch-version", required=True)
    surface = parser.add_mutually_exclusive_group(required=True)
    surface.add_argument("--surface-manifest", type=Path)
    surface.add_argument("--surface-sha256")
    parser.add_argument("--receipt", action=_Source, metavar="RECEIPT")
    parser.add_argument("--manual", action=_Source, nargs=3, metavar=("VERSION", "SYSTEM_DIR", "FAMILIES"))
    parser.add_argument("--proven", default="", help="comma list of hand-proven families (MAINTAINER_PROVEN)")
    parser.add_argument("--previous", type=Path)
    parser.add_argument("--no-carry", action="store_true", help="do not carry over the previous list's other entries")
    parser.add_argument("--issued-utc", help="default: today, 00:00:00Z")
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        names: list[str] = []
        if args.surface_manifest:
            sha, names = surface_from_manifest(args.surface_manifest)
        else:
            sha = args.surface_sha256
        previous = check(args.previous.read_bytes()) if args.previous else None
        doc = build_list(etch_version=args.etch_version, surface_sha256=sha, sources=args.sources, module_names=names,
                         previous=previous, carry=not args.no_carry, issued_utc=args.issued_utc,
                         proven=[name.strip() for name in args.proven.split(",") if name.strip()])
        data = render(doc)
        check(data)
    except (ListError, etch_compat.CompatError, OSError, ValueError) as exc:
        print(f"make_altium_compat_list: {exc}", file=sys.stderr)
        return 2
    args.out.write_bytes(data)
    print(f"wrote {args.out}: serial {doc['serial']}, {len(doc['entries'])} entries (unsigned)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
