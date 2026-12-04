#!/usr/bin/env python3
"""Re-derive S1/S3 Altium binding candidates for a new installation.

This tool never edits config/native-bindings.json.  It emits proposed entries and
an impact report; live proof and a known-answer canary are required before promotion.
"""

from __future__ import annotations

import argparse
import copy
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import subprocess
import tempfile


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def find_module(root: Path, name: str) -> Path | None:
    folded = name.casefold()
    return next((path for path in root.rglob("*") if path.is_file() and path.name.casefold() == folded), None)


def pe_exports(path: Path) -> set[str]:
    data = path.read_bytes()
    pe = struct.unpack_from("<I", data, 0x3C)[0]
    if data[pe : pe + 4] != b"PE\0\0":
        raise ValueError(f"not a PE image: {path}")
    coff = pe + 4
    section_count = struct.unpack_from("<H", data, coff + 2)[0]
    optional_size = struct.unpack_from("<H", data, coff + 16)[0]
    optional = coff + 20
    magic = struct.unpack_from("<H", data, optional)[0]
    directory = optional + (112 if magic == 0x20B else 96 if magic == 0x10B else 0)
    if directory == optional:
        raise ValueError(f"unknown PE optional-header magic 0x{magic:x}: {path}")
    export_rva, _ = struct.unpack_from("<II", data, directory)
    sections = []
    section = optional + optional_size
    for index in range(section_count):
        row = section + index * 40
        virtual_size, virtual_address, raw_size, raw_offset = struct.unpack_from("<IIII", data, row + 8)
        sections.append((virtual_address, max(virtual_size, raw_size), raw_offset))

    def offset(rva: int) -> int:
        for address, size, raw in sections:
            if address <= rva < address + size:
                return raw + rva - address
        raise ValueError(f"RVA 0x{rva:x} outside sections: {path}")

    if export_rva == 0:
        return set()
    export = offset(export_rva)
    name_count = struct.unpack_from("<I", data, export + 24)[0]
    names_rva = struct.unpack_from("<I", data, export + 32)[0]
    names = set()
    for index in range(name_count):
        name_rva = struct.unpack_from("<I", data, offset(names_rva) + index * 4)[0]
        start = offset(name_rva)
        end = data.index(b"\0", start)
        names.add(data[start:end].decode("ascii", errors="strict"))
    return names


def managed_rows(inspector_project: Path, modules: list[Path], type_names: set[str]) -> dict[tuple[str, str, tuple[str, ...]], dict]:
    if not modules:
        return {}
    with tempfile.TemporaryDirectory(prefix="etch-abi-upgrade-") as temporary:
        output = Path(temporary) / "abi.json"
        environment = dict(os.environ)
        environment["ETCH_ABI_FILTER"] = "^(?:" + "|".join(re.escape(value) for value in sorted(type_names)) + ")$"
        command = ["dotnet", "run", "--project", str(inspector_project), "--", str(output), *map(str, modules)]
        subprocess.run(command, check=True, env=environment, stdout=subprocess.DEVNULL)
        document = json.loads(output.read_text(encoding="utf-8"))
    rows: dict[tuple[str, str, tuple[str, ...]], dict] = {}
    for assembly in document["assemblies"]:
        for type_row in assembly["interesting_types"]:
            for method in type_row["methods"]:
                parameters = tuple(normalize_type(value["type"]) for value in method["parameters"])
                rows[(type_row["full_name"], method["name"], parameters)] = method_row(type_row, method)
    return rows


def method_row(type_row: dict, method: dict) -> dict:
    row = {"type": type_row["full_name"], "method": method["name"],
           "returns": normalize_type(method["return_type"]),
           "parameters": [normalize_type(value["type"]) for value in method["parameters"]]}
    disp_id = next((value.get("fixed_int32") for value in method.get("custom_attributes", []) if value.get("type") == "System.Runtime.InteropServices.DispIdAttribute"), None)
    if disp_id is not None:
        row["disp_id"] = disp_id  # a null JSON DispId is not a valid resolver declaration
    attributes = {value.get("type"): value for value in type_row.get("custom_attributes", [])}
    guid = attributes.get("System.Runtime.InteropServices.GuidAttribute", {}).get("fixed_string")
    interface_kind = attributes.get("System.Runtime.InteropServices.InterfaceTypeAttribute", {}).get("fixed_int32")
    if guid and interface_kind == 1:
        row["interface_iid"] = guid
    return row


def proposed_method(expected: dict, observed: dict) -> dict:
    result = dict(observed)
    if "result_field" in expected:
        result["result_field"] = expected["result_field"]
    return result


def normalize_type(value: str) -> str:
    aliases = {
        "Void": "System.Void", "Boolean": "System.Boolean", "Int32": "System.Int32",
        "String": "System.String", "Double": "System.Double", "Object": "System.Object", "IntPtr": "System.IntPtr",
    }
    return aliases.get(value, value)


def method_specs(resolution: dict) -> list[dict]:
    return resolution.get("methods", [resolution])


def api_signature_set(path: Path | None) -> set[str]:
    if path is None:
        return set()
    document = json.loads(path.read_text(encoding="utf-8"))
    result = set()
    for assembly in document.get("assemblies", []):
        for type_row in assembly.get("interesting_types", []):
            for method in type_row.get("methods", []):
                parameters = ",".join(normalize_type(value["type"]) for value in method.get("parameters", []))
                result.add(f"{type_row['full_name']}.{method['name']}({parameters})->{normalize_type(method['return_type'])}")
    return result


def module_set_hash(stamp: Path | None, module_hashes: dict[str, str]) -> str:
    rows: dict[str, str] = {}
    if stamp:
        for line in stamp.read_text(encoding="utf-8").splitlines():
            name, separator, digest = line.rpartition(" ")
            if separator:
                rows[name.casefold()] = digest.casefold()
    else:
        rows = {name.casefold(): digest.casefold() for name, digest in module_hashes.items()}
    payload = "".join(f"{name} {rows[name]}\n" for name in sorted(rows))
    return "sha256:" + hashlib.sha256(payload.encode()).hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--bindings", type=Path, required=True)
    parser.add_argument("--altium-root", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--altium-version", required=True,
                        help="numeric X2.exe file version of the new installation, e.g. 26.10.1.5; selects the build at run time")
    parser.add_argument("--template-build")
    parser.add_argument("--build-stamp", type=Path)
    parser.add_argument("--abi-inspector", type=Path, default=Path(__file__).parents[1] / "native/managed-plugin/tools/AbiInspector/AbiInspector.csproj")
    parser.add_argument("--old-api-dump", type=Path)
    parser.add_argument("--new-api-dump", type=Path)
    args = parser.parse_args()

    table = json.loads(args.bindings.read_text(encoding="utf-8"))
    template_key = args.template_build or next(iter(table["builds"]))
    template = table["builds"][template_key]
    module_paths = {name: find_module(args.altium_root, name) for name in template["modules"]}
    module_hashes = {name: sha256(path) for name, path in module_paths.items() if path}
    type_names = {
        method["type"]
        for binding in template["operations"].values()
        if binding["class"] == "S3"
        for method in method_specs(binding["resolution"])
    }
    managed_modules = sorted({path for name, path in module_paths.items() if path and any(binding["module"] == name and binding["class"] == "S3" for binding in template["operations"].values())})
    rows = managed_rows(args.abi_inspector, managed_modules, type_names)
    proposed = copy.deepcopy(template)
    proposed["modules"] = module_hashes
    proposed["altium_version"] = args.altium_version
    status = {}

    for operation, binding in proposed["operations"].items():
        module = module_paths.get(binding["module"])
        stability = binding["class"]
        if module is None:
            status[operation] = {"status": "missing", "reason": "module not found"}
        elif stability == "S1":
            export = binding["resolution"]["export"]
            present = export in pe_exports(module)
            status[operation] = {"status": "candidate" if present else "missing", "export": export}
        elif stability == "S3":
            observed = []
            missing = []
            for expected in method_specs(binding["resolution"]):
                key = (expected["type"], expected["method"], tuple(expected["parameters"]))
                if key not in rows:
                    missing.append({"type": expected["type"], "method": expected["method"], "parameters": expected["parameters"]})
                else:
                    observed.append(proposed_method(expected, rows[key]))
            if not missing:
                binding["resolution"] = {"methods": observed} if "methods" in binding["resolution"] else observed[0]
            status[operation] = {"status": "candidate" if not missing else "missing", "observed": observed, "missing": missing}
        elif stability == "S2":
            status[operation] = {"status": "live-object-required", "reason": "GetIDsOfNames must run through the declared safe object factory"}
        else:
            status[operation] = {"status": "manual-rederivation-required", "reason": f"{stability} is never auto-promoted"}

    old_signatures = api_signature_set(args.old_api_dump)
    new_signatures = api_signature_set(args.new_api_dump)
    result = {
        "schema": "org.etch.altium-native-binding-upgrade-candidates",
        "version": "1.0.0",
        "template_build": template_key,
        "candidate_build": module_set_hash(args.build_stamp, module_hashes),
        "module_paths": {name: str(path) if path else None for name, path in module_paths.items()},
        "module_hashes": module_hashes,
        "operations": status,
        "proposed_build_entry": proposed,
        "api_diff": {
            "removed": sorted(old_signatures - new_signatures),
            "added": sorted(new_signatures - old_signatures),
        } if args.old_api_dump and args.new_api_dump else None,
        "promotion_policy": "proposal only; S1-S3 require staged live proof and a known-answer canary; S4-S5 require manual re-derivation",
    }
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    return 0 if all(value["status"] == "candidate" for value in status.values() if value["status"] not in {"live-object-required", "manual-rederivation-required"}) else 1


if __name__ == "__main__":
    raise SystemExit(main())
