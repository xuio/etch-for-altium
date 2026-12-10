"""Sparse PcbDoc IR: select resources of a pulled PcbDoc root by address and plan from a patch file.

Pure client functions over an IR-v2 root (``manifest.json`` + ``objects/``), no host calls. The pulled root
is never changed: a patch names a few resources, and at plan time it is merged onto its base root into a new
desired root beside the patch (deterministic, so plan and apply bind the same hash). Every resource the patch
does not name equals its observed row there, so it plans as no-op; a plan that still touches one is refused.

Selectable families (resource addresses, ``spec.name`` or globs): dimensions (C03), free primitives (C04),
board-setup layers (B09), rules / classes / xsignals (B14) and placed components (OWN-7: selected by designator, a
patch moves, turns or flips one; ``follow_ops`` lists the footprint copper that moves with it). Copper nets keep the
scoped copper pull.

Remote mode (the host folder is not visible here): the pull mirrors the host root into a client folder over the
artifact route (manifest hash-checked, content-addressed objects fetched only when missing), the patch records the
host root as ``host_base``, and plan/apply upload the merged desired root to a host folder named by its content hash.
"""
from __future__ import annotations

import hashlib
import json
import ntpath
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
    "OWN7": ("component",),
}
# The only component fields a patch may change (placement); written as the IR fields or as `at` (two unit strings,
# H170) and `rotation` (degrees). Everything else on a component row is read-only here (PATCH_FIELD_NOT_WRITABLE).
COMPONENT_WRITABLE = ("at_nm", "rotation_udeg", "side")
SPARSE_TYPES = frozenset(kind for kinds in FAMILIES.values() for kind in kinds)
COPPER_PREFIX = "pcb.copper"
# Collection of a family the board does not have yet (first fill/region/keepout/dimension in a patch); names as
# the PcbDoc bundle writes them, so a new managed resource needs no hand-written patch.collections entry.
NEW_FAMILY_HOMES = {"dimension": "dimensions", "fill": "fills", "region": "regions", "keepout": "keepouts"}

__all__ = ["FAMILIES", "PATCH_SCHEMA", "SPARSE_TYPES", "is_copper_select", "merge", "mirror", "pull", "pull_extras",
           "follow_ops", "refuse_violations", "require_readable", "resolve", "select", "selected_rows", "upload_root"]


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
    spec = resource.get("spec") or {}
    designator = spec.get("designator") if resource.get("resource_type") == "component" else None
    return any(isinstance(value, str) and (value == selector or fnmatchcase(value, selector))
               for value in (resource.get("address"), spec.get("name"), designator))


def selected_rows(collections: dict[str, list[dict]], selectors: Iterable[str]) -> list[tuple[str, dict]]:
    """(collection, resource) pairs whose address or name equals or glob-matches a selector, in bundle order."""
    selectors = [str(item) for item in selectors if str(item).strip()]
    rows = [(name, item) for name, items in sorted(collections.items()) for item in items if isinstance(item, dict)]
    missing = [selector for selector in selectors if not any(_matches(item, selector) for _, item in rows)]
    if missing:
        raise SparseError("SELECT_NO_MATCH", f"no PcbDoc resource matches {', '.join(missing)} "
                          "(selectors match a resource address or name; globs allowed)")
    for selector in selectors:
        twins = [item["address"] for _, item in rows if item.get("resource_type") == "component"
                 and (item.get("spec") or {}).get("designator") == selector]
        if len(twins) > 1:
            raise SparseError("SELECT_DESIGNATOR_AMBIGUOUS", f"designator {selector} names {len(twins)} components "
                              f"({', '.join(twins[:3])}); select one by its address")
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


def _object_relative(digest: str) -> tuple[str, str, str, str]:
    hex_digest = digest.removeprefix("sha256:")
    if len(hex_digest) != 64 or any(char not in "0123456789abcdef" for char in hex_digest):
        raise SparseError("PATCH_BASE_INVALID", f"bad content reference {digest!r} in the PcbDoc bundle")
    return "objects", "sha256", hex_digest[:2], hex_digest[2:]


def _sha256(path: Path) -> str:
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def mirror(stager: Any, native_root: str, local_root: Path) -> dict:
    """Make ``local_root`` an exact copy of the host PcbDoc root ``native_root`` (remote mode).

    The manifest is fetched under its host hash; objects are content-addressed, so each is fetched under the hash its
    reference carries and only when the local copy is missing or different. Objects the new manifest no longer
    reaches are removed, so the mirror always equals the host root."""
    from .design_merkle import _references
    from .etch_daily import download_all
    local_root = Path(local_root)
    manifest_native = ntpath.join(native_root, "manifest.json")
    digest = stager.remote_sha256(manifest_native)
    if digest is None:
        raise SparseError("PATCH_BASE_UNREADABLE", f"the host has no PcbDoc bundle at {native_root} after the pull")
    local_root.mkdir(parents=True, exist_ok=True)
    stager.bridge.download_artifact(manifest_native, digest, local_root / "manifest.json")
    seen: set[str] = set()
    level, downloaded = _references(_manifest(local_root)), 0
    while level:
        fresh = [ref for ref in {ref["hash"]: ref for ref in level}.values() if ref["hash"] not in seen]
        seen.update(ref["hash"] for ref in fresh)
        fetch = []
        for ref in fresh:
            parts = _object_relative(ref["hash"])
            target = local_root.joinpath(*parts)
            if not (target.is_file() and _sha256(target) == parts[2] + parts[3]):
                target.parent.mkdir(parents=True, exist_ok=True)
                fetch.append((ntpath.join(native_root, *parts), parts[2] + parts[3], target))
        download_all(stager.bridge, fetch)
        downloaded += len(fetch)
        level = [child for ref in fresh
                 for child in _references(json.loads(local_root.joinpath(*_object_relative(ref["hash"])).read_bytes()))]
    for path in (local_root / "objects" / "sha256").glob("*/*"):
        if "sha256:" + path.parent.name + path.name not in seen:
            path.unlink()
    return {"objects": len(seen), "downloaded": downloaded}


def _upload_batched(stager: Any, items: list[tuple[Path, str, str]]) -> list[tuple[Path, str, str, bool]] | None:
    """Objects through the batch routes: one hash probe and one write request per batch, not two requests per object
    (each signed request claims a host replay-cache nonce). None when the host has no batch routes."""
    import base64
    from .etch_daily import BATCH_WRITE_BYTES, _chunks, _run_batch
    pending = [item for item in items if stager.slot_reset or stager.manifest.get(item[1]) != item[2]]
    many = getattr(stager, "remote_sha256_many", None)
    if many is None:
        return None
    remote = many([native for _, native, _ in pending]) if pending else {}
    if remote is None:
        return None
    changed = [(local, native, digest, remote.get(native)) for local, native, digest in pending if remote.get(native) != digest]

    def single(item: tuple[Path, str, str, str | None]) -> None:
        local, native, _, current = item
        stager.bridge.upload_artifact(local, native, overwrite=current is not None, expected_current_sha256=current)

    for chunk in _chunks(changed, size=lambda item: item[0].stat().st_size, max_bytes=BATCH_WRITE_BYTES):
        batch = []
        for item in chunk:
            local, native, digest, current = item
            payload = {"path": native, "sha256": digest, "content_base64": base64.b64encode(local.read_bytes()).decode("ascii")}
            if current is not None:
                payload.update(overwrite=True, expected_current_sha256=current)
            batch.append((payload, item))
        if not _run_batch(stager.bridge, "write", batch, lambda replies, done: None, single):
            raise RuntimeError("artifact batch routes disappeared during an upload")
    sent = {native for _, native, _, _ in changed}
    return [(local, native, digest, native in sent) for local, native, digest in items]


def upload_root(stager: Any, local_root: Path, native_root: str) -> dict:
    """Upload a local PcbDoc root to ``native_root`` on the host: objects first, manifest last, unchanged files skipped."""
    from concurrent.futures import ThreadPoolExecutor
    from .etch_daily import DOWNLOAD_WORKERS
    local_root = Path(local_root)
    items = [(path, ntpath.join(native_root, "objects", "sha256", path.parent.name, path.name), _sha256(path))
             for path in sorted((local_root / "objects" / "sha256").glob("*/*"))]
    manifest = local_root / "manifest.json"

    def send(item: tuple[Path, str, str]) -> tuple[Path, str, str, bool]:
        local, native, digest = item
        if not stager.slot_reset and stager.manifest.get(native) == digest:
            return local, native, digest, False
        remote = stager.remote_sha256(native)
        if remote != digest:
            stager.bridge.upload_artifact(local, native, overwrite=remote is not None, expected_current_sha256=remote)
        return local, native, digest, remote != digest

    results = _upload_batched(stager, items) if len(items) > 1 else None
    if results is None and len(items) > 1:
        with ThreadPoolExecutor(max_workers=DOWNLOAD_WORKERS) as pool:
            results = list(pool.map(send, items))
    elif results is None:
        results = [send(item) for item in items]
    results.append(send((manifest, ntpath.join(native_root, "manifest.json"), _sha256(manifest))))
    stager.manifest.set_many([(native, digest, local) for local, native, digest, _ in results])
    return {"objects": len(items), "uploaded": sum(1 for *_, sent in results if sent)}


def pull(bridge: Any, path: str, bundle: str, selectors: Iterable[str], only: str | os.PathLike | None,
         options: dict) -> dict:
    """CLI ``pull <PcbDoc> --select`` / MCP ``etch_pull`` select: host pull of the whole root, reply + patch from it.

    Local mode reads the root the host wrote; remote mode mirrors it into a client folder first (``mirror`` key)."""
    from . import etch_daily
    settings = etch_daily.load_settings()
    remote = not etch_daily._is_local(settings)
    if not remote:
        require_readable(bundle)
    value = bridge.call("design.pcb.pull", {"path": path, "output_directory": bundle, **options})
    root, host_base, extra = Path(bundle).expanduser(), None, {}
    if remote and not (root / "manifest.json").is_file():
        only_path = Path(only).expanduser() if only else None
        root = (only_path.with_name(only_path.stem + ".base") if only_path is not None else
                Path(settings.state_dir) / "pcb-roots" / hashlib.sha1(str(bundle).encode("utf-8")).hexdigest()[:16])
        extra = {"mirror": mirror(etch_daily.Stager(bridge, settings), str(bundle), root)}
        host_base = str(bundle)
    return {**value, **extra, **pull_extras(root, selectors, only, host_base=host_base)}


def pull_extras(root: Path, selectors: Iterable[str] | None, only: Path | None, *, host_base: str | None = None) -> dict:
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
    hint = ownership_hint([item for _, item in picked])
    if hint:
        value["hint"] = hint
    if only is not None:
        only = Path(only).expanduser()
        manifest = _manifest(root)
        document = {"schema": PATCH_SCHEMA, "document_kind": "pcbdoc", "resources": [item for _, item in picked],
                    PATCH_KEY: {"base": _relative(root, only.parent), "base_hash": manifest["content_hash"],
                                "native_sha256": manifest["native"]["sha256"],
                                "collections": {item["address"]: name for name, item in picked},
                                "addresses": [item["address"] for _, item in picked],
                                **({"host_base": host_base} if host_base else {})}}
        only.parent.mkdir(parents=True, exist_ok=True)
        only.write_text(json.dumps(document, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        value["patch_file"] = str(only)
        value["patch_addresses"] = document[PATCH_KEY]["addresses"]
    return value


def merge(base_root: Path, patch: dict, output: Path) -> dict:
    """Write the desired root = base root with the patch's resources swapped in by address; returns the manifest.

    A changed base (manifest content hash) is ``PATCH_BASE_STALE``. A new address is a create in the collection
    the binding names, else the base collection holding that resource type. Nothing is removed unless the patch
    lists it under ``delete``: each address must be a managed base resource of a sparse family
    (``PATCH_DELETE_UNKNOWN`` / ``PATCH_DELETE_NOT_MANAGED`` otherwise) and is left out of the desired root, so the
    plan shows it as a delete op. Omitting a resource from ``resources`` never deletes it.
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
    base_rows = {item.get("address"): item for items in collections.values() for item in items}
    for address, item in list(named.items()):
        if item.get("resource_type") == "component":
            named[address] = _component_edit(item, base_rows.get(address))
    deletes = _deletes(patch, collections, named)
    merged: dict[str, list[dict]] = {}
    for name, items in sorted(collections.items()):
        merged[name] = [named.pop(item["address"]) if item.get("address") in named else item
                        for item in items if item.get("address") not in deletes]
    for address, item in named.items():
        home = homes.get(address) or by_type.get(item["resource_type"]) or NEW_FAMILY_HOMES.get(item["resource_type"])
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


def _rotation_udeg(value: Any, address: str) -> int:
    from decimal import Decimal, InvalidOperation
    text = value.strip().removesuffix("deg").strip() if isinstance(value, str) else value
    if isinstance(text, bool) or not isinstance(text, (int, float, str)):
        raise SparseError("PATCH_RESOURCE_INVALID", f"{address}: rotation {value!r} must be degrees (90, 45.5 or '90deg')")
    try:
        udeg = Decimal(str(text)) * 1_000_000
    except InvalidOperation:
        raise SparseError("PATCH_RESOURCE_INVALID", f"{address}: rotation {value!r} must be degrees (90, 45.5 or '90deg')") from None
    if udeg != udeg.to_integral_value():
        raise SparseError("PATCH_RESOURCE_INVALID", f"{address}: rotation {value!r} is finer than 1 microdegree")
    return int(udeg) % 360_000_000


def _component_edit(item: dict, base: dict | None) -> dict:
    """A patch component row -> the desired row: the base row with only the placement fields changed.

    ``at`` (two unit strings) and ``rotation`` (degrees) are read into ``at_nm`` / ``rotation_udeg``. A changed
    placement makes the row managed (declared ownership: authorizes this write only); an unchanged one stays the base
    row (no op). Any other changed field is PATCH_FIELD_NOT_WRITABLE; a locked component is PATCH_COMPONENT_LOCKED."""
    from . import etch_lengths
    address = item["address"]
    if base is None or base.get("resource_type") != "component":
        raise SparseError("PATCH_RESOURCE_INVALID", f"{address}: a patch moves a placed component of its base root; "
                          "it never creates one (pull with --select <designator> --only)")
    spec = dict(item.get("spec") or {})
    if "at" in spec:
        at = spec.pop("at")
        if not isinstance(at, list) or len(at) != 2:
            raise SparseError("PATCH_RESOURCE_INVALID", f"{address}: at must be [x, y] with units, e.g. [\"23mm\", \"14.5mm\"]")
        try:
            spec["at_nm"] = [etch_lengths.parse_length(value, f"{address} at[{index}]") for index, value in enumerate(at)]
        except etch_lengths.LengthError as error:
            raise SparseError(error.code, str(error)) from None
    if "rotation" in spec:
        spec["rotation_udeg"] = _rotation_udeg(spec.pop("rotation"), address)
    if spec.get("side") not in ("top", "bottom"):
        raise SparseError("PATCH_RESOURCE_INVALID", f"{address}: side must be \"top\" or \"bottom\"")
    at_nm = spec.get("at_nm")
    if (not isinstance(at_nm, list) or len(at_nm) != 2
            or not all(isinstance(value, int) and not isinstance(value, bool) for value in at_nm)):
        raise SparseError("PATCH_RESOURCE_INVALID", f"{address}: at_nm must be two integer nm values (or write at)")
    rotation = spec.get("rotation_udeg")
    if isinstance(rotation, bool) or not isinstance(rotation, int) or not 0 <= rotation < 360_000_000:
        raise SparseError("PATCH_RESOURCE_INVALID", f"{address}: rotation_udeg must be 0..359999999 (or write rotation)")
    before = base.get("spec") or {}
    changed = sorted(key for key in set(spec) | set(before) if spec.get(key) != before.get(key))
    other = [key for key in changed if key not in COMPONENT_WRITABLE]
    if other:
        raise SparseError("PATCH_FIELD_NOT_WRITABLE", f"{address}: a component patch changes only at, rotation and "
                          f"side; it also changes {', '.join(other)}")
    if not changed:
        return deepcopy(base)
    # Only the position lock blocks a move; primitive_lock (Altium "Lock Primitives", on by default) keeps the
    # footprint's own primitives together and moves with the component (BUILD5D).
    if before.get("locked"):
        raise SparseError("PATCH_COMPONENT_LOCKED", f"{address} ({before.get('designator')}) is locked on the board; "
                          "etch does not move a locked component (unlock it in Altium, pull again)")
    desired = deepcopy(base)
    desired["spec"].update({key: spec[key] for key in COMPONENT_WRITABLE})
    desired["ownership"] = "managed"
    return desired


def follow_ops(desired: str | os.PathLike) -> list[dict]:
    """Plan reply rows for a component patch: every base resource that carries a moved component's footprint copper
    (``altium.component_key`` on the row or on its route segments) as its own ``follows-component`` op, so a move
    never changes copper silently. The host apply accepts exactly these (DesignChurnCore); [] for anything else."""
    path = Path(desired).expanduser()
    patch = _load_patch(path)
    if patch is None or not patch[PATCH_KEY].get("base"):
        return []
    base = Path(str(patch[PATCH_KEY]["base"]))
    collections = _collections(base if base.is_absolute() else path.parent / base)
    index = {item.get("address"): item for items in collections.values() for item in items}
    ops: list[dict] = []
    for item in patch.get("resources") or []:
        prior = index.get(item.get("address")) if isinstance(item, dict) else None
        if prior is None or prior.get("resource_type") != "component":
            continue
        after = _component_edit(deepcopy(item), prior)
        key = ((prior.get("spec") or {}).get("source_link") or {}).get("correlation_key")
        if after["spec"] == prior["spec"] or not key:
            continue
        for row in index.values():
            if row is prior or not isinstance(row, dict):
                continue
            own = (row.get("altium") or {}).get("component_key") == key
            segments = sum(1 for segment in (row.get("spec") or {}).get("segments") or []
                           if isinstance(segment, dict) and (segment.get("altium") or {}).get("component_key") == key)
            if own or segments:
                op = {"address": row["address"], "action": "follows-component", "resource_type": row.get("resource_type"),
                      "component": prior["address"], "designator": prior["spec"].get("designator"),
                      "before_component_at_nm": prior["spec"].get("at_nm"), "after_component_at_nm": after["spec"]["at_nm"]}
                if segments:
                    op["segments"] = segments
                ops.append(op)
    return sorted(ops, key=lambda op: op["address"])


def ownership_hint(resources: Iterable[dict]) -> str | None:
    """Pull reply hint: plan skips edits to ``observe`` resources silently, so say how to make an edit count."""
    resources = [item for item in resources if isinstance(item, dict)]
    observed = sum(1 for item in resources if item.get("ownership") == "observe")
    if not observed:
        return None
    return (f'{observed} of {len(resources)} selected resources are "ownership": "observe"; plan ignores edits to '
            'them. Set "ownership": "managed" on each resource you edit in the patch.')


def _deletes(patch: dict, collections: dict[str, list[dict]], named: dict[str, dict]) -> set[str]:
    """The patch's explicit ``delete`` list, checked: managed base resources of a sparse family, not also edited."""
    listed = patch.get("delete") or []
    if not isinstance(listed, list) or not all(isinstance(address, str) for address in listed):
        raise SparseError("PATCH_RESOURCE_INVALID", "patch delete must be a list of resource addresses")
    base = {item.get("address"): item for items in collections.values() for item in items}
    seen: set[str] = set()
    for address in listed:
        if address in seen or address in named:
            raise SparseError("PATCH_RESOURCE_INVALID", f"{address} is listed twice (delete and delete, or delete and "
                              "resources); a patch either edits or deletes an address")
        seen.add(address)
        item = base.get(address)
        if item is None:
            raise SparseError("PATCH_DELETE_UNKNOWN", f"{address}: delete names no resource of the base root; "
                              "pull again with --only and check the address")
        if item.get("resource_type") not in SPARSE_TYPES:
            raise SparseError("SELECT_FAMILY_UNSUPPORTED", f"{address}: resource_type {item.get('resource_type')!r} "
                              "is not in a sparse PcbDoc family")
        if item.get("resource_type") == "component":
            raise SparseError("SELECT_FAMILY_UNSUPPORTED", f"{address}: a patch moves a component, it never deletes one")
        if item.get("ownership") != "managed":
            raise SparseError("PATCH_DELETE_NOT_MANAGED", f"{address} is \"ownership\": \"{item.get('ownership')}\"; "
                              "only a managed resource can be deleted (etch never removes what it does not own)")
    return seen


def plan_options(desired: str | os.PathLike, options: dict) -> dict:
    """Host plan fields a patch implies, under the caller's options (explicit options win).

    ``design.pcb.plan`` requires ``observed_bundle_path`` and ``migration_registry_fingerprint``. For a patch the
    observed root is the one it was pulled from: ``host_base`` (remote mode) or its ``base`` (local mode); the
    fingerprint is this client's migration registry. A plain desired root is left to the caller."""
    path = Path(desired).expanduser()
    patch = _load_patch(path)
    if patch is None:
        return options
    observed = patch[PATCH_KEY].get("host_base")
    if not observed and patch[PATCH_KEY].get("base"):
        base = Path(str(patch[PATCH_KEY]["base"]))
        observed = str(base if base.is_absolute() else path.parent / base)
    from .schema_migrations import REGISTRY_FINGERPRINT
    return {**({"observed_bundle_path": observed} if observed else {}),
            "migration_registry_fingerprint": REGISTRY_FINGERPRINT, **options}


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


def resolve(desired: str | os.PathLike, bridge: Any = None) -> tuple[str, list[str] | None]:
    """A PcbDoc desired argument -> (desired root path for the host, patch addresses or None for a plain root).

    A patch file is merged onto its base into ``<patch stem>.desired/`` beside it. A remote-mode patch (``host_base``)
    also checks the host root is still the mirrored one, then uploads the merged root to
    ``<host_base>.<patch stem>.<content hash>.desired`` on the host and returns that host path (a fresh folder per
    merge result, so no stale objects; plan and apply re-merge to the same hash and reuse it)."""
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
    manifest = merge(base, patch, output)
    named = [item["address"] for item in patch.get("resources") or [] if isinstance(item, dict)]
    named += [address for address in patch.get("delete") or [] if address not in named]
    host_base = patch[PATCH_KEY].get("host_base")
    if not host_base:
        return str(output), named
    if bridge is None:
        raise SparseError("ARGUMENT_INVALID", "a remote-mode patch needs the host connection to upload its merged root")
    from . import etch_daily
    stager = etch_daily.Stager(bridge, etch_daily.load_settings())
    if stager.remote_sha256(ntpath.join(host_base, "manifest.json")) != _sha256(base / "manifest.json"):
        raise SparseError("PATCH_BASE_STALE", f"the host PcbDoc bundle {host_base} changed since this patch was pulled; "
                          "pull again and re-apply your edit to the new patch")
    native = f"{host_base.rstrip(chr(92) + '/')}.{path.stem}.{manifest['content_hash'].removeprefix('sha256:')[:12]}.desired"
    upload_root(stager, output, native)
    return native, named
