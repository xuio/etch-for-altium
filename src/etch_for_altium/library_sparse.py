"""Sparse library IR: select named resources from a bundle and plan from a partial (patch) bundle.

Pure functions, no host calls. A full pull and its bundle file are never changed by this module:
``select`` works on a copy for the reply, and a patch is merged into the pulled (observed) bundle on
the client, so the host plans an ordinary whole-library desired bundle in which every resource the
patch does not name equals its observed spec (a no-op, never a delete).

Short ids: inside a selection, every ``unique_id`` becomes its shortest unambiguous prefix (at least
``SHORT_ID_MIN`` characters) among the ids of that library; ``merge_patch`` maps them back.
"""
from __future__ import annotations

import json
import os
from copy import deepcopy
from fnmatch import fnmatchcase
from pathlib import Path
from typing import Any, Iterable

from .etch_daily import InputError

PATCH_KEY = "patch"
SHORT_ID_MIN = 8


class SparseError(InputError):
    """A refused sparse pull/patch input (an ``etch_daily.InputError``: the CLI/MCP envelopes carry ``code``)."""


def _matches(resource: dict, selector: str) -> bool:
    return any(isinstance(value, str) and (value == selector or fnmatchcase(value, selector))
               for value in (resource.get("address"), resource.get("name")))


def selected_resources(bundle: dict, selectors: Iterable[str]) -> list[dict]:
    """Resources whose address or name equals or glob-matches a selector, in bundle order.

    A selector that matches nothing is an error, so a typo never yields a silently empty patch.
    """
    selectors = [str(item) for item in selectors if str(item).strip()]
    resources = [item for item in bundle.get("resources") or [] if isinstance(item, dict)]
    missing = [selector for selector in selectors if not any(_matches(item, selector) for item in resources)]
    if missing:
        raise SparseError("SELECT_NO_MATCH", f"no library resource matches {', '.join(missing)} "
                          "(selectors match a resource address or name; globs allowed)")
    return [deepcopy(item) for item in resources if any(_matches(item, selector) for selector in selectors)]


def _unique_ids(node: Any, out: list[str]) -> list[str]:
    if isinstance(node, dict):
        for key, value in node.items():
            if key == "unique_id" and isinstance(value, str) and value:
                out.append(value)
            else:
                _unique_ids(value, out)
    elif isinstance(node, list):
        for value in node:
            _unique_ids(value, out)
    return out


def _rewrite_ids(node: Any, mapping: dict[str, str]) -> Any:
    if isinstance(node, dict):
        return {key: (mapping.get(value, value) if key == "unique_id" and isinstance(value, str)
                      else _rewrite_ids(value, mapping)) for key, value in node.items()}
    if isinstance(node, list):
        return [_rewrite_ids(value, mapping) for value in node]
    return node


def short_id_map(all_ids: Iterable[str]) -> dict[str, str]:
    """Full id -> shortest prefix (>= SHORT_ID_MIN) no other id in the library starts with."""
    ids = sorted(set(all_ids))
    mapping: dict[str, str] = {}
    for full in ids:
        size = min(SHORT_ID_MIN, len(full))
        while size < len(full) and sum(other.startswith(full[:size]) for other in ids) > 1:
            size += 1
        mapping[full] = full[:size]
    return mapping


def expand_ids(node: Any, all_ids: Iterable[str]) -> Any:
    """Map short ids back to the library's full ids; an ambiguous prefix is an error, an unknown one stays."""
    ids = sorted(set(all_ids))
    mapping: dict[str, str] = {}
    for short in set(_unique_ids(node, [])):
        if short in ids:
            continue
        hits = [full for full in ids if full.startswith(short)]
        if len(hits) > 1:
            raise SparseError("SHORT_ID_AMBIGUOUS", f"unique_id {short} matches {len(hits)} ids; use a longer prefix")
        if hits:
            mapping[short] = hits[0]
    return _rewrite_ids(node, mapping)


def select(bundle: dict, selectors: Iterable[str], *, short_ids: bool = True) -> dict:
    """Compact reply rows for the selected resources (the bundle itself is not changed)."""
    rows = selected_resources(bundle, selectors)
    if short_ids:
        rows = _rewrite_ids(rows, short_id_map(_unique_ids(bundle.get("resources"), [])))
    return {"library_kind": bundle.get("library_kind"), "resource_count": len(bundle.get("resources") or []),
            "selected_count": len(rows), "short_ids": short_ids, "resources": rows}


def patch_document(bundle: dict, selectors: Iterable[str], *, base: str, base_hash: str,
                   library_sha256: str | None, short_ids: bool = True) -> dict:
    """A patch file: the bundle header plus only the selected resources and a ``patch`` binding to its base."""
    picked = select(bundle, selectors, short_ids=short_ids)
    document = {key: deepcopy(value) for key, value in bundle.items()
                if key not in {"resources", "assets", "content_hash"}}
    document["resources"] = picked["resources"]
    document[PATCH_KEY] = {"base": base, "base_hash": base_hash, "library_sha256": library_sha256,
                           "short_ids": short_ids, "addresses": [item["address"] for item in picked["resources"]]}
    return document


def is_patch(document: Any) -> bool:
    return isinstance(document, dict) and isinstance(document.get(PATCH_KEY), dict)


def merge_patch(base: dict, patch: dict, *, base_hash: str | None = None, library_sha256: str | None = None) -> dict:
    """Full desired bundle = base (observed) with the patch's resources swapped in by address.

    ``base_hash`` / ``library_sha256`` are the current values; a mismatch with the patch binding means the
    base is stale (``PATCH_BASE_STALE``): planning would push old specs back onto unnamed resources.
    A patch resource whose address is new is appended (a create). Nothing is ever removed.
    """
    binding = patch.get(PATCH_KEY) or {}
    for label, current, bound in (("base bundle", base_hash, binding.get("base_hash")),
                                  ("library file", library_sha256, binding.get("library_sha256"))):
        if not bound:
            raise SparseError("PATCH_BINDING_MISSING", f"patch has no {label} hash; write it with `etch pull --only`")
        if current is not None and current != bound:
            raise SparseError("PATCH_BASE_STALE", f"the {label} changed since this patch was pulled; "
                              "pull again and re-apply your edit to the new patch")
    if patch.get("library_kind") != base.get("library_kind"):
        raise SparseError("PATCH_KIND_MISMATCH", "patch and base bundle library kinds differ")
    all_ids = _unique_ids(base.get("resources"), [])
    resources = expand_ids(deepcopy(patch.get("resources") or []), all_ids)
    named: dict[str, dict] = {}
    for item in resources:
        if not isinstance(item, dict) or not isinstance(item.get("address"), str):
            raise SparseError("PATCH_RESOURCE_INVALID", "every patch resource needs an address")
        if item["address"] in named:
            raise SparseError("PATCH_RESOURCE_INVALID", f"duplicate patch address {item['address']}")
        named[item["address"]] = item
    merged = {key: deepcopy(value) for key, value in base.items() if key not in {PATCH_KEY, "content_hash"}}
    out: list[dict] = []
    for item in base.get("resources") or []:
        out.append(named.pop(item["address"]) if item.get("address") in named else deepcopy(item))
    merged["resources"] = out + list(named.values())
    if "moved" in patch:
        merged["moved"] = deepcopy(patch["moved"])
    return merged


def patch_violations(plan: dict, addresses: Iterable[str]) -> list[dict]:
    """Plan rows that change or block a resource the patch did not name (should be none)."""
    named = set(addresses)
    return [{"address": op.get("address"), "action": op.get("action")} for op in plan.get("operations") or []
            if op.get("address") not in named and op.get("address") != "library.layer_profile"
            and op.get("action") not in {"no-op", "preserve"}]


def _relative(path: Path, start: Path) -> str:
    try:
        return os.path.relpath(path.resolve(), start.resolve())
    except ValueError:      # another drive on Windows
        return str(path.resolve())


def pull_extras(bundle_path: Path, library_path: Path | None, selectors: Iterable[str] | None,
                only: Path | None) -> dict:
    """``pull --select`` / ``--only`` reply keys; reads the bundle ``pull`` just wrote and never rewrites it."""
    from . import etch_daily, library_state
    picked = [item for item in (selectors or []) if item]
    if only is not None and not picked:
        raise SparseError("ARGUMENT_INVALID", "--only FILE (MCP only) needs --select (MCP select) to name the resources")
    if not picked:
        return {}
    bundle = library_state.load(bundle_path)
    value: dict = {"selected": select(bundle, picked)}
    if only is not None:
        only = Path(only).expanduser()
        library_sha = etch_daily.sha256_file(library_path) if library_path is not None and library_path.is_file() else None
        document = patch_document(bundle, picked, base=_relative(Path(bundle_path), only.parent),
                                  base_hash=library_state.content_hash(bundle), library_sha256=library_sha)
        only.parent.mkdir(parents=True, exist_ok=True)
        only.write_text(json.dumps(document, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        value["patch_file"] = str(only)
        value["patch_addresses"] = document[PATCH_KEY]["addresses"]
    return value


def resolve_patch(desired_path: Path, document: dict, library_path: Path | None) -> tuple[dict, list[str]]:
    """A loaded patch file -> (full desired bundle merged onto its base, the patch addresses)."""
    from . import etch_daily, library_state
    if not is_patch(document):       # the full-form loader may drop unknown keys: take the binding from the file
        raw = json.loads(Path(desired_path).read_text(encoding="utf-8-sig"))
        document = {**document, PATCH_KEY: raw[PATCH_KEY]}
    binding = document[PATCH_KEY]
    base_path = Path(str(binding.get("base") or "")).expanduser()
    if not binding.get("base"):
        raise SparseError("PATCH_BINDING_MISSING", "patch has no base bundle path; write it with `etch pull --only`")
    if not base_path.is_absolute():
        base_path = Path(desired_path).parent / base_path
    if not base_path.is_file():
        raise SparseError("PATCH_BASE_NOT_FOUND", f"patch base bundle {base_path} not found; pull again with --only")
    base = library_state.load(base_path)
    library_sha = etch_daily.sha256_file(library_path) if library_path is not None and library_path.is_file() else None
    merged = merge_patch(base, document, base_hash=library_state.content_hash(base), library_sha256=library_sha)
    addresses = [item["address"] for item in document.get("resources") or [] if isinstance(item, dict)]
    return merged, addresses


def refuse_violations(plan: dict, addresses: Iterable[str] | None) -> None:
    """Fail closed: a patch plan that touches an unnamed resource is never applied."""
    if addresses is None:
        return
    rows = patch_violations(plan, addresses)
    if rows:
        shown = ", ".join(f"{row['address']} ({row['action']})" for row in rows[:5])
        raise SparseError("PATCH_SCOPE_VIOLATION", f"the plan for this patch changes {len(rows)} resource(s) it does not "
                          f"name: {shown}; the base is stale, pull again with --only")
