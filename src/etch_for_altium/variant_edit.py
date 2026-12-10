from __future__ import annotations

"""Turn a pulled `project-variants` bundle plus a declarative edit into a desired bundle.

`design.variant.pull` writes the observed bundle; `design.variant.plan`/`apply` take a desired
bundle of the same shape in which the edited resources are `ownership: managed`. This helper
builds that desired bundle so no one has to hand-build the content-addressed tree.

Edit file (JSON)::

    {"variant": "Lite",                       # semantic name (the Altium variant description)
     "internal_name": "Lite",                 # optional, new variants only (default: "Variant", Altium's usual label)
     "unique_id": "ABCDEFGH",                 # optional, new variants only (default: derived from the name)
     "parameters": {"Assembly": "lite"},      # optional variant parameters (replace the set)
     "not_fitted": ["R8"],                    # designators that are not fitted in this variant
     "parameter_variations": {"R13": {"Comment": "22k"}},   # fitted, with varied parameters
     "fitted": ["R5"],                        # optional: drop an existing variation's not-fitted mark
     "alternates": {"R2": "RES_0603"}}        # optional: fitted with a library alternate (its library reference)

An alternate's library link (library, library reference, footprint) is copied from a component in the pull
that already uses that library reference; a reference no component uses, or one whose users disagree on
library or footprint, is refused (the edit never invents a library identity). Altium stores an alternate as
the linked part's Comment next to a full-path library link and derives the name from that link on reopen
(h4 corpus; a by-name link reads back with an empty name). So each alternate also needs a native
library.inspect (include_primitives) result of its library (`--library`, repeatable): the link is written
by that full path and the alternate is named by the part's Comment; without one the edit is refused.

Resources the edit does not name stay as observed (`ownership: observe`) and are ignored by the
planner. The output mirrors what a later pull of the applied project reads back, so a repeat
plan against that pull is empty.

Usage: python -m etch_for_altium.variant_edit --observed <dir with manifest.json> --edit edit.json --output <dir>
       [--library <library.inspect output JSON> ...]
"""

import argparse
import hashlib
import json
from pathlib import Path
import string
import sys
import unicodedata
from typing import Any

from .design_merkle import VERSION, build_bundle, read_collections, read_root_document

RESOURCE_SCHEMA = "org.etch.project-variant-resource"
EDIT_FIELDS = {"variant", "internal_name", "unique_id", "parameters", "not_fitted", "parameter_variations", "fitted", "alternates"}
LIBRARY_IDENTIFIER_FULL_PATH = 3  # TLibIdentifierKind eLibIdentifierKind_FullPath (Any, NameNoType, NameWithType, FullPath)
VARIANT_FLAGS = ("allow_variation_past_mask", "allow_fabrication_outputs", "overwrite_schematic_symbol", "overwrite_pcb_footprint")


class VariantEditError(ValueError):
    pass


def stable_id(value: str) -> str:
    """Same 20-hex id as VariantMirrorCodec.StableId."""
    return hashlib.sha256(unicodedata.normalize("NFC", value).encode("utf-8")).hexdigest()[:20]


def variant_address(unique_id: str, name: str) -> str:
    return "variant/" + stable_id("name:" + name if not unique_id else "uid:" + unique_id)


def derived_unique_id(name: str) -> str:
    """Deterministic 8-letter Altium-style unique id for a new variant."""
    digest = hashlib.sha256(("etch-variant:" + unicodedata.normalize("NFC", name)).encode("utf-8")).digest()
    return "".join(string.ascii_uppercase[byte % 26] for byte in digest[:8])


def _resource(address: str, resource_type: str, spec: dict[str, Any], kind: str, properties: dict[str, Any]) -> dict[str, Any]:
    return {
        "schema": RESOURCE_SCHEMA, "version": VERSION, "address": address, "resource_type": resource_type,
        "ownership": "managed", "spec": spec,
        "altium": {"object_kind": kind, "round_trip_required": True, "properties": properties},
    }


def _strings(value: Any, field: str) -> list[str]:
    if value is None:
        return []
    if not isinstance(value, list) or not all(isinstance(item, str) and item for item in value):
        raise VariantEditError(f"{field} must be a list of designators")
    return value


def _string_map(value: Any, field: str) -> dict[str, str]:
    if value is None:
        return {}
    if not isinstance(value, dict) or not all(isinstance(k, str) and k and isinstance(v, str) for k, v in value.items()):
        raise VariantEditError(f"{field} must map names to strings")
    return dict(value)


def _basename(path: str) -> str:
    return path.replace("\\", "/").rsplit("/", 1)[-1]


def _is_full_path(path: str) -> bool:
    return len(path) > 2 and (path[1:3] in (":\\", ":/") or path.startswith("\\\\") or path.startswith("/"))


def read_library_inspect(text: str) -> dict[str, Any]:
    """Parse `etch call library.inspect` output (progress lines, then the job JSON) or a bare result."""
    start = text.find("{")
    if start < 0:
        raise VariantEditError("library file holds no JSON")
    value = json.loads(text[start:])
    return value.get("result", value) if isinstance(value, dict) else {}


def _library_alternate(libraries: list[dict[str, Any]], designator: str, library: str, library_reference: str) -> tuple[str, str]:
    """(full library path, Comment) of library_reference in the inspected library whose file name is library."""
    for lib in libraries:
        lib = lib.get("result", lib)
        path = lib.get("path") or ""
        if _basename(path).lower() != _basename(library).lower():
            continue
        for component in lib.get("components") or []:
            if component.get("name") != library_reference:
                continue
            if not _is_full_path(path):
                raise VariantEditError(f"alternate {designator}: library path {path!r} is not a full path")
            comments = [p.get("specific", {}).get("value") for p in component.get("primitives") or []
                        if (p.get("specific") or {}).get("kind") == "parameter" and str((p.get("specific") or {}).get("name", "")).lower() == "comment"]
            comment = comments[0] if len(comments) == 1 and isinstance(comments[0], str) else ""
            if not comment.strip() or comment.startswith("="):
                raise VariantEditError(f"alternate {designator}: {library_reference} in {path} has no Comment value "
                                       "(inspect it with include_primitives; an indirect '=' Comment is not supported)")
            return path, comment
    raise VariantEditError(f"alternate {designator}: {library_reference} needs a library.inspect (include_primitives) of {library}: "
                           "Altium names an alternate by the part's Comment and links it by full library path")


def apply_edit(resources: list[dict[str, Any]], edit: dict[str, Any], libraries: list[dict[str, Any]] | None = None) -> tuple[list[dict[str, Any]], dict[str, Any]]:
    """Return (resources with the edit applied, summary). Pure function; raises VariantEditError."""
    unknown = sorted(set(edit) - EDIT_FIELDS)
    if unknown:
        raise VariantEditError("edit has unknown fields: " + ", ".join(unknown))
    name = edit.get("variant")
    if not isinstance(name, str) or not name.strip():
        raise VariantEditError("variant (the semantic name) is required")
    not_fitted = _strings(edit.get("not_fitted"), "not_fitted")
    fitted = _strings(edit.get("fitted"), "fitted")
    variations = edit.get("parameter_variations") or {}
    if not isinstance(variations, dict):
        raise VariantEditError("parameter_variations must map designators to parameter maps")
    variations = {designator: _string_map(params, f"parameter_variations[{designator}]") for designator, params in variations.items()}
    alternates = _string_map(edit.get("alternates") or {}, "alternates")
    if any(not value.strip() for value in alternates.values()):
        raise VariantEditError("alternates must map designators to a non-empty library reference")
    named = not_fitted + fitted + list(variations) + list(alternates)
    duplicates = sorted({d.upper() for d in named if [n.upper() for n in named].count(d.upper()) > 1})
    if duplicates:
        raise VariantEditError("designator named more than once: " + ", ".join(duplicates))

    by_address = {r["address"]: json.loads(json.dumps(r)) for r in resources}
    components: dict[str, list[dict[str, Any]]] = {}
    for r in by_address.values():
        if r.get("resource_type") == "component-correlation":
            components.setdefault(r["spec"]["physical_designator"].upper(), []).append(r)
    variants = [r for r in by_address.values() if r.get("resource_type") == "variant" and r["spec"].get("name") == name]
    if len(variants) > 1:
        raise VariantEditError(f"variant name is ambiguous: {name}")
    created = not variants
    if created:
        if "unique_id" in edit and (not isinstance(edit["unique_id"], str) or not edit["unique_id"]):
            raise VariantEditError("unique_id must be a non-empty string")
        uid = edit.get("unique_id") or derived_unique_id(name)
        if any(r.get("resource_type") == "variant" and r["altium"]["properties"].get("unique_id") == uid for r in by_address.values()):
            raise VariantEditError(f"unique_id already used by another variant: {uid}")
        address = variant_address(uid, name)
        variant = _resource(address, "variant", {"name": name, "description": None, "parameters": {}}, "IProjectVariant", {
            "unique_id": uid, "internal_name": edit.get("internal_name") or "Variant", **{flag: False for flag in VARIANT_FLAGS}})
        by_address[address] = variant
    else:
        if "unique_id" in edit or "internal_name" in edit:
            raise VariantEditError("unique_id and internal_name apply to new variants only")
        variant = variants[0]
        variant["ownership"] = "managed"
        address = variant["address"]
    if "parameters" in edit:
        variant["spec"]["parameters"] = _string_map(edit["parameters"], "parameters")

    def component_for(designator: str) -> dict[str, Any]:
        matches = components.get(designator.upper(), [])
        if len(matches) != 1:
            raise VariantEditError(f"designator {'is ambiguous' if matches else 'not found'}: {designator}")
        return matches[0]

    def variation_for(designator: str) -> dict[str, Any]:
        component = component_for(designator)
        key = address + "/" + component["address"]
        if key in by_address:
            by_address[key]["ownership"] = "managed"
            return by_address[key]
        native = component["altium"]["properties"]
        row = _resource(key, "component-variation", {
            "variant_address": address, "component_address": component["address"], "fitted": True,
            "alternate_part": None, "parameters": {}}, "IComponentVariation", {
            "physical_designator": component["spec"]["physical_designator"], "unique_id": native.get("unique_id") or "",
            "kind": "fitted", "calculated_alternate_part": "", "reference_group_option": "", "alternate_link": None,
            "component": json.loads(json.dumps(native))})
        by_address[key] = row
        return row

    changed: list[str] = []
    for designator in not_fitted:
        row = variation_for(designator)
        row["spec"].update(fitted=False, alternate_part=None)
        row["altium"]["properties"].update(kind="not-fitted", alternate_link=None)
        changed.append(row["address"])
    for designator in fitted:
        row = variation_for(designator)
        row["spec"].update(fitted=True, alternate_part=None)
        row["altium"]["properties"].update(kind="fitted", alternate_link=None)
        changed.append(row["address"])
    for designator, library_reference in alternates.items():
        own = component_for(designator)["spec"]
        if own.get("library_reference") == library_reference:
            raise VariantEditError(f"{designator} already uses library reference {library_reference}: not an alternate")
        identities = {(r["spec"].get("source_library") or "", r["spec"].get("footprint") or "")
                      for rows in components.values() for r in rows if r["spec"].get("library_reference") == library_reference}
        if not identities:
            raise VariantEditError(f"no component in the pull uses library reference {library_reference}: its library is unknown")
        if len(identities) > 1 or not next(iter(identities))[0]:
            raise VariantEditError(f"library reference {library_reference} has no single library and footprint in the pull")
        library, footprint = next(iter(identities))
        library_path, comment = _library_alternate(libraries or [], designator, library, library_reference)
        row = variation_for(designator)
        # Altium keeps an alternate's name as the varied Comment (corpus 66/66 Kind=2 lines carry
        # ParamVariation Comment=<AlternatePart>); without it AlternatePart reads back empty after reopen.
        row["spec"].update(fitted=True, alternate_part=comment,
                           parameters={**(row["spec"].get("parameters") or {}), "Comment": comment})
        row["altium"]["properties"].update(kind="alternate", alternate_link={
            "identifier_kind": LIBRARY_IDENTIFIER_FULL_PATH, "library_identifier": library_path,
            "symbol_reference": library_reference, "design_item_id": library_reference, "source_library": library,
            "database_table": None, "vault_guid": None, "item_guid": None, "revision_guid": None, "footprint": footprint,
            "same_footprint": footprint == (own.get("footprint") or ""), "display": "", "valid": True, "linked_to_vault": False})
        changed.append(row["address"])
    for designator, params in variations.items():
        row = variation_for(designator)
        row["spec"]["parameters"] = params
        if row["address"] not in changed:
            changed.append(row["address"])
    ordered = [by_address[key] for key in sorted(by_address)]
    summary = {"variant": name, "variant_address": address, "unique_id": variant["altium"]["properties"]["unique_id"],
               "created": created, "managed_addresses": [address, *changed]}
    return ordered, summary


def build_desired(observed: Path, edit: dict[str, Any], output: Path, libraries: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    manifest_path = observed / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    if manifest.get("document_kind") != "project-variants":
        raise VariantEditError("observed bundle is not a project-variants bundle")
    loss = read_root_document(manifest_path, observed, "loss")
    if loss.get("complete") is not True or loss.get("blockers"):
        raise VariantEditError("observed bundle is observe-only (loss report not complete)")
    collections = read_collections(manifest_path, observed)
    resources, summary = apply_edit(collections.get("resources", []), edit, libraries)
    if output.exists() and any(output.iterdir()):
        raise VariantEditError(f"output directory is not empty: {output}")
    result = build_bundle({
        "document_kind": "project-variants", "document_id": manifest["document_id"], "native": manifest["native"],
        "policy_hash": manifest["policy_hash"], "collections": {"resources": resources}, "loss_report": loss,
        "assets": read_root_document(manifest_path, observed, "assets"),
    }, output)
    return {**summary, "manifest_path": str(output / "manifest.json"), "content_hash": result["manifest"]["content_hash"]}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="python -m etch_for_altium.variant_edit", description="Build a desired project-variants bundle from a pulled bundle plus a declarative edit.")
    parser.add_argument("--observed", required=True, type=Path, help="pulled bundle directory (manifest.json + objects/)")
    parser.add_argument("--edit", required=True, type=Path, help="edit JSON file")
    parser.add_argument("--output", required=True, type=Path, help="new, empty directory for the desired bundle")
    parser.add_argument("--library", action="append", default=[], type=Path,
                        help="library.inspect (include_primitives) output of an alternate's library; repeatable")
    args = parser.parse_args(argv)
    try:
        libraries = [read_library_inspect(path.read_text(encoding="utf-8")) for path in args.library]
        summary = build_desired(args.observed, json.loads(args.edit.read_text(encoding="utf-8")), args.output, libraries)
    except (VariantEditError, ValueError, KeyError, OSError) as error:
        print(json.dumps({"ok": False, "error": str(error)}), file=sys.stderr)
        return 2
    print(json.dumps({"ok": True, **summary}, indent=1))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
