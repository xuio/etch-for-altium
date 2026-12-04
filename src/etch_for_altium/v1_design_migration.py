from __future__ import annotations

"""Independent Python cross-check for lossless v1 → IR-v2 wrapping.

The migration is intentionally structural: the complete v1 document becomes
one content-addressed compatibility leaf.  No source field is projected,
renamed, normalized with domain rules, or discarded.
"""

from copy import deepcopy
from dataclasses import dataclass
import unicodedata
from typing import Any

from .design_merkle import canonical_bytes, qualified_hash


VERSION = "2.0.0"
WRAPPER_SCHEMA = "org.etch.wrapped-v1-resource"
RECEIPT_SCHEMA = "org.etch.design-migration-receipt"


@dataclass(frozen=True)
class Step:
    id: str
    source_schema: str
    source_version: str
    document_kind: str


REGISTRY = (
    Step("wrap-library-bundle-1.0.0-as-ir-v2-leaf", "org.etch.library-bundle", "1.0.0", "library"),
    Step("wrap-schematic-bundle-1.0.0-as-ir-v2-leaf", "org.etch.schematic-bundle", "1.0.0", "schdoc"),
)


def registry_fingerprint() -> str:
    manifest = {
        "schema": "org.etch.design-migration-registry",
        "version": VERSION,
        "steps": [
            {
                "id": step.id,
                "source_schema": step.source_schema,
                "source_version": step.source_version,
                "target_schema": WRAPPER_SCHEMA,
                "target_version": VERSION,
                "mode": "lossless-compatibility-leaf",
            }
            for step in sorted(REGISTRY, key=lambda item: item.id)
        ],
    }
    return qualified_hash(manifest)


def wrap_document(source: dict[str, Any], address: str) -> dict[str, Any]:
    if not isinstance(address, str) or not address.strip():
        raise ValueError("a v1 compatibility leaf requires a stable address")
    step = _resolve(source)
    wrapped = {
        "schema": WRAPPER_SCHEMA,
        "version": VERSION,
        "address": unicodedata.normalize("NFC", address),
        "resource_type": "v1-compatibility-leaf",
        "ownership": "observe",
        "source": {
            "schema": step.source_schema,
            "version": step.source_version,
            "semantic_hash": qualified_hash(source),
            "legacy_content_hash": deepcopy(source.get("content_hash")),
        },
        "migration": {
            "step_id": step.id,
            "registry_fingerprint": registry_fingerprint(),
            "mode": "lossless-compatibility-leaf",
        },
        "payload": deepcopy(source),
    }
    wrapped["content_hash"] = qualified_hash(wrapped)
    return wrapped


def unwrap_document(wrapped: dict[str, Any]) -> dict[str, Any]:
    _validate_wrapper(wrapped)
    return deepcopy(wrapped["payload"])


def verify_wrap(source: dict[str, Any], wrapped: dict[str, Any]) -> dict[str, Any]:
    expected = wrap_document(source, _required_string(wrapped, "address"))
    _validate_wrapper(wrapped)
    unwrapped = unwrap_document(wrapped)
    equal = canonical_bytes(source) == canonical_bytes(unwrapped)
    deterministic = canonical_bytes(expected) == canonical_bytes(wrapped)
    if not equal:
        raise ValueError("lossless v1 wrapping proof failed: unwrapped canonical bytes differ from source")
    if not deterministic:
        raise ValueError("v1 wrapper is not the deterministic registered migration result")
    return {
        "status": "verified",
        "source_schema": source["schema"],
        "source_version": source["version"],
        "source_semantic_hash": qualified_hash(source),
        "wrapped_content_hash": wrapped["content_hash"],
        "unwrapped_semantic_hash": qualified_hash(unwrapped),
        "semantic_diff_empty": True,
        "canonical_bytes_equal": True,
        "deterministic": True,
        "registry_fingerprint": registry_fingerprint(),
        "native_mutation_performed": False,
    }


def create_receipt(source: dict[str, Any], wrapped: dict[str, Any]) -> dict[str, Any]:
    verification = verify_wrap(source, wrapped)
    receipt = {
        "schema": RECEIPT_SCHEMA,
        "version": VERSION,
        "status": "passed",
        "dry_run": True,
        "native_mutation_performed": False,
        "address": wrapped["address"],
        "source_schema": verification["source_schema"],
        "source_version": verification["source_version"],
        "source_semantic_hash": verification["source_semantic_hash"],
        "wrapped_content_hash": verification["wrapped_content_hash"],
        "unwrapped_semantic_hash": verification["unwrapped_semantic_hash"],
        "old_root": verification["source_semantic_hash"],
        "new_root": verification["wrapped_content_hash"],
        "step_id": wrapped["migration"]["step_id"],
        "registry_fingerprint": registry_fingerprint(),
        "semantic_diff_empty": True,
        "canonical_bytes_equal": True,
        "dropped_paths": [],
        "authority": "M9 registry; exact canonical source/payload reverse proof",
    }
    receipt["content_hash"] = qualified_hash(receipt)
    return receipt


def _resolve(source: dict[str, Any]) -> Step:
    schema = _required_string(source, "schema")
    version = _required_string(source, "version")
    matches = [step for step in REGISTRY if step.source_schema == schema and step.source_version == version]
    if len(matches) == 1:
        return matches[0]
    if not matches:
        raise ValueError(f"no registered lossless v1 wrapper for {schema} {version}")
    raise ValueError(f"ambiguous lossless v1 wrapper for {schema} {version}")


def _validate_wrapper(wrapped: dict[str, Any]) -> None:
    allowed = {"schema", "version", "address", "resource_type", "ownership", "source", "migration", "payload", "content_hash"}
    unknown = sorted(set(wrapped) - allowed)
    if unknown:
        raise ValueError(f"wrapped v1 resource has unknown fields: {', '.join(unknown)}")
    if _required_string(wrapped, "schema") != WRAPPER_SCHEMA or _required_string(wrapped, "version") != VERSION:
        raise ValueError("unsupported wrapped v1 resource schema/version")
    if _required_string(wrapped, "resource_type") != "v1-compatibility-leaf" or _required_string(wrapped, "ownership") != "observe":
        raise ValueError("v1 compatibility leaves are observe-only")
    _required_string(wrapped, "address")
    payload = wrapped.get("payload")
    if not isinstance(payload, dict):
        raise ValueError("wrapped v1 resource has no object payload")
    step = _resolve(payload)
    source = wrapped.get("source")
    if not isinstance(source, dict):
        raise ValueError("wrapped v1 resource has no source descriptor")
    if _required_string(source, "schema") != step.source_schema or _required_string(source, "version") != step.source_version:
        raise ValueError("wrapped v1 source descriptor does not match the payload")
    if _required_string(source, "semantic_hash") != qualified_hash(payload):
        raise ValueError("wrapped v1 source semantic hash mismatch")
    if source.get("legacy_content_hash") != payload.get("content_hash"):
        raise ValueError("wrapped v1 legacy content hash was not retained exactly")
    migration = wrapped.get("migration")
    if not isinstance(migration, dict):
        raise ValueError("wrapped v1 resource has no migration descriptor")
    if (_required_string(migration, "step_id") != step.id
            or _required_string(migration, "registry_fingerprint") != registry_fingerprint()
            or _required_string(migration, "mode") != "lossless-compatibility-leaf"):
        raise ValueError("wrapped v1 migration descriptor is stale or unsupported")
    if _required_string(wrapped, "content_hash") != qualified_hash(wrapped):
        raise ValueError("wrapped v1 resource content_hash mismatch")


def _required_string(value: dict[str, Any], key: str) -> str:
    result = value.get(key)
    if not isinstance(result, str) or not result:
        raise ValueError(f"missing string: {key}")
    return result
