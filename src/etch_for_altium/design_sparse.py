"""Sparse PcbDoc IR: select resources of a pulled PcbDoc root by address and plan from a patch file.

Pure client functions over an IR-v2 root (``manifest.json`` + ``objects/``), no host calls. The pulled root
is never changed: a patch names a few resources, and at plan time it is merged onto its base root into a new
desired root beside the patch (deterministic, so plan and apply bind the same hash). Every resource the patch
does not name equals its observed row there, so it plans as no-op; a plan that still touches one is refused.

Selectable families (resource addresses, ``spec.name`` or globs): dimensions (C03), free primitives (C04),
board-setup layers (B09) and rules / classes / xsignals (B14). Copper nets keep the scoped copper pull.
"""
from __future__ import annotations

import json
import os
from copy import deepcopy
from fnmatch import fnmatchcase
from pathlib import Path
from typing import Any, Iterable

from .library_sparse import PATCH_KEY, SparseError, refuse_violations

PATCH_SCHEMA = "org.etch.design-patch"
FAMILIES = {
    "C03": ("dimension",),
    "C04": ("text", "fill", "region", "keepout"),
    "B09": ("layer-stack", "mechanical-layer", "layer-pair", "layer-set"),
    "B14": ("rule", "class", "xsignal"),
}
SPARSE_TYPES = frozenset(kind for kinds in FAMILIES.values() for kind in kinds)
COPPER_PREFIX = "pcb.copper"

__all__ = ["FAMILIES", "PATCH_SCHEMA", "SPARSE_TYPES", "is_copper_select", "merge", "pull_extras",
           "refuse_violations", "require_readable", "resolve", "select", "selected_rows"]


def is_copper_select(scope: str | None, selectors: Iterable[str] | None) -> bool:
    """True for the scoped copper pull (``--scope`` or ``pcb.copper.*`` selectors); False for a sparse resource pull."""
    items = [str(item) for item in selectors or [] if str(item).strip()]
    copper = [item for item in items if item.startswith(COPPER_PREFIX)]
    if copper and len(copper) != len(items):
        raise SparseError("ARGUMENT_INVALID", "--select mixes copper net addresses and other resources; pull them separately")
    return scope is not None or bool(copper)


def require_readable(bundle: str | os.PathLike) -> None:
    """Before the host pull: a sparse PcbDoc pull reads the root it writes, so its folder must be visible here."""
    parent = Path(bundle).expanduser().parent
    if not parent.is_dir():
        raise SparseError("PATCH_BASE_UNREADABLE", f"--bundle {bundle} is not on a path this client can read (local mode "
                          "or a shared folder); a sparse PcbDoc pull needs one. Copper nets: --select pcb.copper.net[\"<net>\"]")


def _collections(root: Path) -> dict[str, list[dict[str, Any]]]:
    from .design_merkle import read_collections
    manifest = Path(root) / "manifest.json"
    if not manifest.is_file():
        raise SparseError("PATCH_BASE_UNREADABLE", f"no PcbDoc bundle at {root} on this machine; a sparse PcbDoc pull "
                          "needs --bundle on a path this client can read (local mode or a shared folder)")
    return read_collections(manifest, Path(root))


def _manifest(root: Path) -> dict[str, Any]:
    return json.loads((Path(root) / "manifest.json").read_bytes())


def _matches(resource: dict, selector: str) -> bool:
    name = (resource.get("spec") or {}).get("name")
    return any(isinstance(value, str) and (value == selector or fnmatchcase(value, selector))
               for value in (resource.get("address"), name))


def selected_rows(collections: dict[str, list[dict]], selectors: Iterable[str]) -> list[tuple[str, dict]]:
    """(collection, resource) pairs whose address or name equals or glob-matches a selector, in bundle order."""
    selectors = [str(item) for item in selectors if str(item).strip()]
    rows = [(name, item) for name, items in sorted(collections.items()) for item in items if isinstance(item, dict)]
    missing = [selector for selector in selectors if not any(_matches(item, selector) for _, item in rows)]
    if missing:
        raise SparseError("SELECT_NO_MATCH", f"no PcbDoc resource matches {', '.join(missing)} "
                          "(selectors match a resource address or name; globs allowed)")
    picked = [(name, deepcopy(item)) for name, item in rows if any(_matches(item, selector) for selector in selectors)]
    other = sorted({item.get("resource_type") or "?" for _, item in picked} - SPARSE_TYPES)
    if other:
        raise SparseError("SELECT_FAMILY_UNSUPPORTED", f"sparse PcbDoc pulls cover {', '.join(sorted(SPARSE_TYPES))}; "
                          f"the selection also matches {', '.join(other)} (copper nets: --select pcb.copper.net[...])")
    return picked


def select(root: Path, selectors: Iterable[str]) -> dict:
    """Compact reply rows for the selected resources (the root itself is not changed)."""
    collections = _collections(root)
    picked = selected_rows(collections, selectors)
    return {"document_kind": "pcbdoc", "resource_count": sum(len(items) for items in collections.values()),
            "selected_count": len(picked), "resources": [item for _, item in picked]}


def _relative(path: Path, start: Path) -> str:
    try:
        return os.path.relpath(Path(path).resolve(), Path(start).resolve())
    except ValueError:      # another drive on Windows
        return str(Path(path).resolve())


def pull_extras(root: Path, selectors: Iterable[str] | None, only: Path | None) -> dict:
    """``pull <PcbDoc> --select`` / ``--only`` reply keys from the root the pull just wrote (never rewritten)."""
    picked_selectors = [item for item in (selectors or []) if item]
    if only is not None and not picked_selectors:
        raise SparseError("ARGUMENT_INVALID", "--only FILE (MCP only) needs --select (MCP select) to name the resources")
    if not picked_selectors:
        return {}
    root = Path(root)
    collections = _collections(root)
    picked = selected_rows(collections, picked_selectors)
    value: dict = {"selected": {"document_kind": "pcbdoc",
                                "resource_count": sum(len(items) for items in collections.values()),
                                "selected_count": len(picked), "resources": [item for _, item in picked]}}
    if only is not None:
        only = Path(only).expanduser()
        manifest = _manifest(root)
        document = {"schema": PATCH_SCHEMA, "document_kind": "pcbdoc", "resources": [item for _, item in picked],
                    PATCH_KEY: {"base": _relative(root, only.parent), "base_hash": manifest["content_hash"],
                                "native_sha256": manifest["native"]["sha256"],
                                "collections": {item["address"]: name for name, item in picked},
                                "addresses": [item["address"] for _, item in picked]}}
        only.parent.mkdir(parents=True, exist_ok=True)
        only.write_text(json.dumps(document, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        value["patch_file"] = str(only)
        value["patch_addresses"] = document[PATCH_KEY]["addresses"]
    return value


def merge(base_root: Path, patch: dict, output: Path) -> dict:
    """Write the desired root = base root with the patch's resources swapped in by address; returns the manifest.

    A changed base (manifest content hash) is ``PATCH_BASE_STALE``. A new address is a create in the collection
    the binding names, else the base collection holding that resource type. Nothing is ever removed.
    """
    from .design_merkle import build_bundle, read_root_document
    binding = patch.get(PATCH_KEY) or {}
    if not binding.get("base_hash"):
        raise SparseError("PATCH_BINDING_MISSING", "patch has no base root hash; write it with `etch pull --only`")
    if patch.get("document_kind") != "pcbdoc":
        raise SparseError("PATCH_KIND_MISMATCH", "this patch is not a PcbDoc patch")
    base_root = Path(base_root)
    collections = _collections(base_root)
    manifest = _manifest(base_root)
    if manifest.get("content_hash") != binding["base_hash"] or manifest["native"]["sha256"] != binding.get("native_sha256"):
        raise SparseError("PATCH_BASE_STALE", "the PcbDoc bundle changed since this patch was pulled; "
                          "pull again and re-apply your edit to the new patch")
    homes = binding.get("collections") or {}
    by_type = {item.get("resource_type"): name for name, items in collections.items() for item in items}
    named: dict[str, dict] = {}
    for item in deepcopy(patch.get("resources") or []):
        if not isinstance(item, dict) or not isinstance(item.get("address"), str):
            raise SparseError("PATCH_RESOURCE_INVALID", "every patch resource needs an address")
        if item["address"] in named:
            raise SparseError("PATCH_RESOURCE_INVALID", f"duplicate patch address {item['address']}")
        if item.get("resource_type") not in SPARSE_TYPES:
            raise SparseError("SELECT_FAMILY_UNSUPPORTED", f"{item['address']}: resource_type "
                              f"{item.get('resource_type')!r} is not in a sparse PcbDoc family")
        named[item["address"]] = item
    merged: dict[str, list[dict]] = {}
    for name, items in sorted(collections.items()):
        merged[name] = [named.pop(item["address"]) if item.get("address") in named else item for item in items]
    for address, item in named.items():
        home = homes.get(address) or by_type.get(item["resource_type"])
        if home is None:
            raise SparseError("PATCH_RESOURCE_INVALID", f"{address}: no collection for a new {item['resource_type']}; "
                              "add it to the patch binding's collections map")
        merged.setdefault(home, []).append(item)
    manifest_path = base_root / "manifest.json"
    source = {key: manifest[key] for key in ("document_kind", "document_id", "native", "policy_hash")}
    source["collections"] = merged
    source["loss_report"] = read_root_document(manifest_path, base_root, "loss")
    source["assets"] = read_root_document(manifest_path, base_root, "assets")
    return build_bundle(source, Path(output))["manifest"]


def _load_patch(path: Path) -> dict | None:
    if not path.is_file() or path.suffix.lower() != ".json":
        return None
    try:
        document = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return None
    if isinstance(document, dict) and document.get("schema") == PATCH_SCHEMA and isinstance(document.get(PATCH_KEY), dict):
        return document
    return None


def resolve(desired: str | os.PathLike) -> tuple[str, list[str] | None]:
    """A PcbDoc desired argument -> (desired root path for the host, patch addresses or None for a plain root).

    A patch file is merged onto its base into ``<patch stem>.desired/`` beside it."""
    path = Path(desired).expanduser()
    patch = _load_patch(path)
    if patch is None:
        return str(desired), None
    base = Path(str(patch[PATCH_KEY].get("base") or ""))
    if not patch[PATCH_KEY].get("base"):
        raise SparseError("PATCH_BINDING_MISSING", "patch has no base root path; write it with `etch pull --only`")
    if not base.is_absolute():
        base = path.parent / base
    if not (base / "manifest.json").is_file():
        raise SparseError("PATCH_BASE_NOT_FOUND", f"patch base bundle {base} not found; pull again with --only")
    output = path.with_name(path.stem + ".desired")
    if output.exists():
        if not (output / "manifest.json").is_file():
            raise SparseError("ARGUMENT_INVALID", f"{output} exists and is not a merged patch root; move it away")
        import shutil
        shutil.rmtree(output)       # the previous merge of this patch; rebuilt below, byte-identical for the same inputs
    merge(base, patch, output)
    return str(output), [item["address"] for item in patch.get("resources") or [] if isinstance(item, dict)]
