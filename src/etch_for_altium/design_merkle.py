from __future__ import annotations

"""Independent Python cross-check for etch IR v2 canonical/Merkle state."""

from dataclasses import dataclass, field
import hashlib
import json
from pathlib import Path
import unicodedata
from typing import Any, Iterable


VERSION = "2.0.0"
LEAF_CAPACITY = 32


class InvalidUnicodeError(ValueError):
    """Text the C# content store refuses: .NET Normalize(FormC) throws on U+FFFE (C# is the reference)."""
    code = "INVALID_UNICODE_CODE_POINTS"


def _nfc(value: str) -> str:
    """NFC like C# Normalize(NormalizationForm.FormC), including its refusal of U+FFFE.

    Measured on .NET 10 (ICU): U+FFFE and lone surrogates throw; U+FFFF, U+FDD0 and supplementary noncharacters
    normalize, so they stay accepted here. Lone surrogates (also a split pair, which a Python str can hold) are
    refused with the same error instead of a bare UnicodeEncodeError from the UTF-8 encode.
    """
    if any("\ud800" <= char <= "\udfff" for char in value):
        raise InvalidUnicodeError("INVALID_UNICODE_CODE_POINTS: String contains invalid Unicode code points (lone surrogate).")
    if "\ufffe" in value:
        raise InvalidUnicodeError("INVALID_UNICODE_CODE_POINTS: String contains invalid Unicode code points (U+FFFE).")
    return unicodedata.normalize("NFC", value)


def _normalize(value: Any, *, root: bool = False) -> Any:
    if value is None or isinstance(value, bool):
        return value
    if isinstance(value, int):
        if value < -(2**63) or value > 2**63 - 1:
            raise ValueError(f"IR v2 integer outside signed 64-bit range: {value}")
        return value
    if isinstance(value, float):
        raise ValueError("IR v2 forbids floating-point JSON numbers")
    if isinstance(value, str):
        return _nfc(value)
    if isinstance(value, list):
        return [_normalize(item) for item in value]
    if isinstance(value, dict):
        normalized: dict[str, Any] = {}
        for raw_key, item in value.items():
            if not isinstance(raw_key, str):
                raise ValueError("JSON object keys must be strings")
            key = _nfc(raw_key)
            if key in normalized:
                raise ValueError("Unicode key normalization collision")
            if root and key == "content_hash":
                continue
            normalized[key] = _normalize(item)
        return {key: normalized[key] for key in sorted(normalized)}
    raise ValueError(f"unsupported canonical JSON type: {type(value).__name__}")


_SHORT_ESCAPES = {'"': '\\"', "\\": "\\\\", "\n": "\\n", "\r": "\\r", "\t": "\\t", "\b": "\\b", "\f": "\\f"}
_ESCAPED_CATEGORIES = frozenset(("Cc", "Cs", "Co", "Cn", "Zl", "Zp"))


def _json_string(text: str) -> str:
    """One JSON string as the C# content store writes it (System.Text.Json UnsafeRelaxedJsonEscaping): short escapes
    for quote, backslash, \\n \\r \\t \\b \\f; uppercase \\uXXXX for other controls, unassigned, private-use, surrogate,
    line/paragraph separator, non-ASCII space and U+FEFF characters; every non-BMP character as an uppercase surrogate
    pair; a lone surrogate as \\uFFFD; everything else raw UTF-8. Unassigned follows this Python's Unicode version."""
    out = ['"']
    for char in text:
        code = ord(char)
        if 0x20 <= code < 0x7F and char not in _SHORT_ESCAPES:
            out.append(char)
        elif char in _SHORT_ESCAPES:
            out.append(_SHORT_ESCAPES[char])
        elif code > 0xFFFF:
            code -= 0x10000
            out.append(f"\\u{0xD800 + (code >> 10):04X}\\u{0xDC00 + (code & 0x3FF):04X}")
        elif 0xD800 <= code <= 0xDFFF:
            out.append("\\uFFFD")
        elif code == 0xFEFF or unicodedata.category(char) in _ESCAPED_CATEGORIES or (unicodedata.category(char) == "Zs" and code != 0x20):
            out.append(f"\\u{code:04X}")
        else:
            out.append(char)
    out.append('"')
    return "".join(out)


def _canonical_text(value: Any) -> str:
    if value is None:
        return "null"
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, int):
        return str(value)
    if isinstance(value, str):
        return _json_string(value)
    if isinstance(value, list):
        return "[" + ",".join(_canonical_text(item) for item in value) + "]"
    # keys in ordinal UTF-16 order like C# StringComparer.Ordinal (equals code point order for BMP-only keys)
    items = sorted(value.items(), key=lambda pair: pair[0].encode("utf-16-be", "surrogatepass"))
    return "{" + ",".join(f"{_json_string(key)}:{_canonical_text(item)}" for key, item in items) + "}"


def canonical_bytes(value: Any, *, keep_content_hash: bool = False) -> bytes:
    """Compact canonical JSON bytes, byte-equal to C# DesignMerkle.CanonicalBytes (NFC, sorted keys, same escapes).
    ``keep_content_hash`` keeps a root ``content_hash`` (a file that stores its own hash, C# skipRootContentHash false)."""
    return _canonical_text(_normalize(value, root=not keep_content_hash)).encode("utf-8", "surrogatepass")


def qualified_hash(value: Any) -> str:
    return "sha256:" + hashlib.sha256(canonical_bytes(value)).hexdigest()


def manifest_hash_payload(value: dict[str, Any]) -> dict[str, Any]:
    """Return portable manifest identity while retaining advisory native path."""
    payload = json.loads(json.dumps(value))
    payload.pop("content_hash", None)
    native = payload.get("native")
    if isinstance(native, dict):
        native.pop("path", None)
    return payload


def manifest_hash(value: dict[str, Any]) -> str:
    return qualified_hash(manifest_hash_payload(value))


@dataclass
class ObjectStore:
    objects: dict[str, bytes] = field(default_factory=dict)

    def add(self, value: dict[str, Any], media_type: str) -> dict[str, Any]:
        if not media_type:
            raise ValueError("content object requires a media type")
        data = canonical_bytes(value)
        digest = "sha256:" + hashlib.sha256(data).hexdigest()
        prior = self.objects.get(digest)
        if prior is not None and prior != data:
            raise ValueError(f"content-address collision: {digest}")
        self.objects[digest] = data
        return {"hash": digest, "media_type": media_type, "bytes": len(data)}

    def write_to(self, root: Path) -> None:
        for digest, data in sorted(self.objects.items()):
            hex_digest = digest.removeprefix("sha256:")
            path = root / "objects" / "sha256" / hex_digest[:2] / hex_digest[2:]
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)


def _media_type(schema: str) -> str:
    known = {
        "org.etch.pcb-resource": "application/vnd.etch.pcb-resource+json",
        "org.etch.pcb-route-geometry": "application/vnd.etch.pcb-route-geometry+json",
        "org.etch.multiboard-resource": "application/vnd.etch.multiboard-resource+json",
        "org.etch.wrapped-v1-resource": "application/vnd.etch.wrapped-v1-resource+json",
        "org.etch.output-job-resource": "application/vnd.etch.output-job-resource+json",
        "org.etch.project-variant-resource": "application/vnd.etch.project-variant-resource+json",
        "org.etch.draftsman-resource": "application/vnd.etch.draftsman-resource+json",
        "org.etch.workspace-resource": "application/vnd.etch.workspace-resource+json",
    }
    if schema not in known:
        raise ValueError(f"unsupported IR-v2 resource schema: {schema}")
    return known[schema]


def _expected_media_type(value: dict[str, Any]) -> str:
    schema = value.get("schema")
    fixed = {
        "org.etch.design-root": "application/vnd.etch.design-root+json",
        "org.etch.asset-index": "application/vnd.etch.asset-index+json",
        "org.etch.design-loss-report": "application/vnd.etch.loss-report+json",
        "org.etch.merkle-node": "application/vnd.etch.merkle-node+json",
    }
    return fixed.get(str(schema)) or _media_type(str(schema or ""))


def build_collection(resources: Iterable[dict[str, Any]], store: ObjectStore) -> dict[str, Any]:
    entries = []
    addresses: set[str] = set()
    for resource in resources:
        address = _nfc(str(resource.get("address") or ""))
        if not address:
            raise ValueError("every Merkle resource requires a nonempty address")
        if address in addresses:
            raise ValueError(f"duplicate resource address: {address}")
        addresses.add(address)
        if resource.get("version") != VERSION:
            raise ValueError(f"resource is not IR v2: {address}")
        schema = str(resource.get("schema") or "")
        if not schema:
            raise ValueError(f"resource has no schema: {address}")
        object_ref = store.add(resource, _media_type(schema))
        entries.append((address, hashlib.sha256(address.encode()).hexdigest(), object_ref))
    entries.sort(key=lambda row: row[0])
    return _build_node(entries, store, "", 0)


def _build_node(entries: list[tuple[str, str, dict[str, Any]]], store: ObjectStore, prefix: str, depth: int) -> dict[str, Any]:
    if len(entries) <= LEAF_CAPACITY or depth >= 64:
        leaf = {
            "schema": "org.etch.merkle-node",
            "version": VERSION,
            "kind": "leaf",
            "prefix": prefix,
            "entries": [
                {"address": address, "key_hash": "sha256:" + key_hash, "object": object_ref}
                for address, key_hash, object_ref in sorted(entries)
            ],
        }
        return store.add(leaf, "application/vnd.etch.merkle-node+json")
    groups: dict[str, list[tuple[str, str, dict[str, Any]]]] = {}
    for entry in entries:
        groups.setdefault(entry[1][depth], []).append(entry)
    branch = {
        "schema": "org.etch.merkle-node",
        "version": VERSION,
        "kind": "internal",
        "prefix": prefix,
        "children": {key: _build_node(groups[key], store, prefix + key, depth + 1) for key in sorted(groups)},
    }
    return store.add(branch, "application/vnd.etch.merkle-node+json")


def build_bundle(source: dict[str, Any], output: Path) -> dict[str, Any]:
    allowed = {"document_kind", "document_id", "native", "policy_hash", "collections", "loss_report", "assets"}
    unknown = sorted(set(source) - allowed)
    if unknown:
        raise ValueError(f"bundle input has unknown fields: {', '.join(unknown)}")
    kind = str(source.get("document_kind") or "")
    if kind not in {"pcbdoc", "mbadoc", "schdoc", "pcblib", "schlib", "outjob", "project-variants", "pcbdwf", "dsnwrk", "release"}:
        raise ValueError(f"unsupported IR-v2 document kind: {kind}")
    native = source.get("native")
    if not isinstance(native, dict) or set(native) != {"path", "sha256", "provider_fingerprint"}:
        raise ValueError("native binding must contain exactly path, sha256, and provider_fingerprint")
    if not native["path"] or not _qualified(native["sha256"]) or not _qualified(native["provider_fingerprint"]):
        raise ValueError("native binding is invalid")
    store = ObjectStore()
    collection_refs: dict[str, Any] = {}
    for name, resources in sorted((source.get("collections") or {}).items()):
        if not isinstance(resources, list):
            raise ValueError(f"collection must be an array: {name}")
        collection_refs[name] = {"resource_count": len(resources), "root": build_collection(resources, store)}
    board = {"schema": "org.etch.design-root", "version": VERSION, "document_kind": kind, "collections": collection_refs}
    board_ref = store.add(board, "application/vnd.etch.design-root+json")
    assets = source.get("assets") or {"schema": "org.etch.asset-index", "version": VERSION, "assets": []}
    if assets.get("schema") != "org.etch.asset-index" or assets.get("version") != VERSION:
        raise ValueError("invalid asset index schema/version")
    assets_ref = store.add(assets, "application/vnd.etch.asset-index+json")
    loss = source["loss_report"]
    if loss.get("schema") != "org.etch.design-loss-report" or loss.get("version") != VERSION:
        raise ValueError("invalid loss report schema/version")
    loss_ref = store.add(loss, "application/vnd.etch.loss-report+json")
    manifest = {
        "schema": "org.etch.design-manifest",
        "version": VERSION,
        "document_kind": kind,
        "document_id": _nfc(str(source["document_id"])),
        "native": source["native"],
        "policy_hash": source["policy_hash"],
        "roots": {"board": board_ref, "assets": assets_ref, "loss": loss_ref},
    }
    manifest["content_hash"] = manifest_hash(manifest)
    output.mkdir(parents=True, exist_ok=True)
    store.write_to(output)
    (output / "manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return {"manifest": manifest, "object_count": len(store.objects), "object_hashes": sorted(store.objects)}


def verify_bundle(manifest_path: Path, object_root: Path) -> dict[str, Any]:
    manifest_data = manifest_path.read_bytes()
    if manifest_data.startswith(b"\xef\xbb\xbf"):
        raise ValueError("manifest must be UTF-8 without BOM")
    manifest = json.loads(manifest_data)
    if manifest.get("schema") != "org.etch.design-manifest" or manifest.get("version") != VERSION:
        raise ValueError("unsupported design manifest")
    if manifest.get("content_hash") != manifest_hash(manifest):
        raise ValueError("manifest content_hash mismatch")
    visited: set[str] = set()
    active: set[str] = set()

    def visit(reference: dict[str, Any]) -> None:
        digest = reference["hash"]
        if not _qualified(digest):
            raise ValueError(f"invalid content object hash: {digest}")
        if digest in active:
            raise ValueError(f"cyclic content reference: {digest}")
        if digest in visited:
            return
        active.add(digest)
        hex_digest = digest.removeprefix("sha256:")
        path = object_root / "objects" / "sha256" / hex_digest[:2] / hex_digest[2:]
        if not path.is_file():
            raise ValueError(f"missing content object: {digest}")
        data = path.read_bytes()
        if "sha256:" + hashlib.sha256(data).hexdigest() != digest:
            raise ValueError(f"content object hash mismatch: {digest}")
        if len(data) != reference["bytes"]:
            raise ValueError(f"content object byte count mismatch: {digest}")
        value = json.loads(data)
        if data != canonical_bytes(value):
            raise ValueError(f"content object is not canonical: {digest}")
        expected_media = _expected_media_type(value)
        if reference.get("media_type") != expected_media:
            raise ValueError(f"content object media type mismatch for {digest}: {reference.get('media_type')} != {expected_media}")
        for child in _references(value):
            visit(child)
        active.remove(digest)
        visited.add(digest)

    for reference in manifest["roots"].values():
        visit(reference)
    store_root = object_root / "objects" / "sha256"
    for path in store_root.glob("*/*"):
        relative = path.parent.name + path.name
        if len(relative) != 64 or any(char not in "0123456789abcdefABCDEF" for char in relative):
            raise ValueError(f"invalid content object path: {path}")
        digest = "sha256:" + relative.lower()
        if digest not in visited:
            raise ValueError(f"unreferenced content object: {digest}")
    return {"status": "verified", "manifest_hash": manifest["content_hash"], "object_count": len(visited), "authority": "independent Python canonical bytes plus recursive content-address verification"}


def read_collections(manifest_path: Path, object_root: Path) -> dict[str, list[dict[str, Any]]]:
    verify_bundle(manifest_path, object_root)
    manifest = json.loads(manifest_path.read_bytes())

    def read_ref(reference: dict[str, Any]) -> dict[str, Any]:
        digest = reference["hash"].removeprefix("sha256:")
        return json.loads((object_root / "objects" / "sha256" / digest[:2] / digest[2:]).read_bytes())

    def read_node(reference: dict[str, Any], rows: list[dict[str, Any]]) -> None:
        node = read_ref(reference)
        if node["kind"] == "leaf":
            rows.extend(read_ref(entry["object"]) for entry in node["entries"])
            return
        if node["kind"] != "internal":
            raise ValueError(f"unknown Merkle node kind: {node['kind']}")
        for key in sorted(node["children"]):
            read_node(node["children"][key], rows)

    board = read_ref(manifest["roots"]["board"])
    result: dict[str, list[dict[str, Any]]] = {}
    for name, collection in sorted(board["collections"].items()):
        result[name] = []
        read_node(collection["root"], result[name])
    return result


def read_root_document(manifest_path: Path, object_root: Path, root_name: str) -> dict[str, Any]:
    """Read one root document after recursively verifying the complete bundle."""
    verify_bundle(manifest_path, object_root)
    manifest = json.loads(manifest_path.read_bytes())
    reference = manifest.get("roots", {}).get(root_name)
    if not isinstance(reference, dict):
        raise ValueError(f"manifest has no {root_name} root")
    digest = reference["hash"].removeprefix("sha256:")
    return json.loads((object_root / "objects" / "sha256" / digest[:2] / digest[2:]).read_bytes())


def diff_bundles(before_manifest: Path, before_root: Path, after_manifest: Path, after_root: Path) -> dict[str, Any]:
    def index(manifest_path: Path, object_root: Path) -> dict[str, str]:
        verify_bundle(manifest_path, object_root)
        manifest = json.loads(manifest_path.read_bytes())

        def read_ref(reference: dict[str, Any]) -> dict[str, Any]:
            digest = reference["hash"].removeprefix("sha256:")
            return json.loads((object_root / "objects" / "sha256" / digest[:2] / digest[2:]).read_bytes())

        result: dict[str, str] = {}
        def walk(reference: dict[str, Any]) -> None:
            node = read_ref(reference)
            if node["kind"] == "leaf":
                for entry in node["entries"]:
                    if entry["address"] in result: raise ValueError(f"duplicate resource address across collections: {entry['address']}")
                    result[entry["address"]] = entry["object"]["hash"]
            else:
                for key in sorted(node["children"]): walk(node["children"][key])
        board = read_ref(manifest["roots"]["board"])
        for collection in board["collections"].values(): walk(collection["root"])
        return result

    before, after = index(before_manifest, before_root), index(after_manifest, after_root)
    changes = []
    for address in sorted(set(before) | set(after)):
        if before.get(address) == after.get(address): continue
        changes.append({"address": address, "action": "create" if address not in before else "delete" if address not in after else "update",
                        "before_hash": before.get(address), "after_hash": after.get(address)})
    return {"schema": "org.etch.design-resource-diff", "version": VERSION, "change_count": len(changes), "changes": changes,
            "authority": "verified Merkle leaf address/object references; unchanged resource bodies are not decoded"}


def _qualified(value: Any) -> bool:
    return isinstance(value, str) and len(value) == 71 and value.startswith("sha256:") and all(char in "0123456789abcdef" for char in value[7:])


def _references(value: Any) -> list[dict[str, Any]]:
    found: list[dict[str, Any]] = []
    if isinstance(value, dict):
        if set(("hash", "media_type", "bytes")).issubset(value):
            found.append(value)
        else:
            for item in value.values():
                found.extend(_references(item))
    elif isinstance(value, list):
        for item in value:
            found.extend(_references(item))
    return found
