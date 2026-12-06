from __future__ import annotations

"""Independent Altium-free verifier/replayer for native SCH↔PCB sync artifacts."""

from copy import deepcopy
import json
from pathlib import Path
import re
from typing import Any

from .design_merkle import qualified_hash


ARTIFACT_SCHEMA = "org.etch.design-sync-result"
SEMANTIC_SCHEMA = "org.etch.design-sync-semantic"
VERSION = "1.0.0"
PROVIDER_FINGERPRINT = qualified_hash({
    "provider": "org.etch.design-sync",
    "version": VERSION,
    "revision": "project-options-hash-bound",
    "canonical_fields": "difference-id,kind,fields,project-pcb-schematic-document-hashes,project-options-hash,comparison-policy,provider-fingerprint",
})
COMPARISON_POLICY = {
    "direction": "schematic-to-pcb",
    "mode": "compare-only",
    "native_compare_mode": "eCompareOnly",
    "target": "pcb",
}
_SHA = re.compile(r"^sha256:[0-9a-f]{64}$")
_ABSOLUTE_PATH = re.compile(r"^(?:[A-Za-z]:[\\/]|\\\\|/)")
_DENIED_KEY_FRAGMENTS = ("address", "path", "host", "mtime", "process", "session", "timestamp")


def _only(value: dict[str, Any], allowed: set[str], context: str) -> None:
    unknown = sorted(set(value) - allowed)
    if unknown:
        raise ValueError(f"unknown {context} fields: {len(unknown)} not allowed (field names are not echoed)")


def _string(value: dict[str, Any], key: str) -> str:
    result = value.get(key)
    if not isinstance(result, str) or not result:
        raise ValueError(f"required string missing: {key}")
    return result


def _portable_pre_hash(value: Any, key: str | None = None) -> None:
    if key is not None:
        lowered = key.casefold()
        if key != "difference_id" and (lowered == "id" or any(fragment in lowered for fragment in _DENIED_KEY_FRAGMENTS)):
            raise ValueError(f"volatile field is forbidden in sync canonical payload: {key}")
    if isinstance(value, dict):
        for child_key, child in value.items():
            _portable_pre_hash(child, child_key)
    elif isinstance(value, list):
        for child in value:
            _portable_pre_hash(child, key)
    elif isinstance(value, str) and _ABSOLUTE_PATH.match(value):
        raise ValueError("filesystem paths are forbidden in sync canonical payload")


def hash_payload(artifact: dict[str, Any]) -> dict[str, Any]:
    """Return the exact portable pre-hash form after full artifact validation."""
    return deepcopy(verify(artifact)["canonical"])


def verify(artifact: dict[str, Any]) -> dict[str, Any]:
    _only(artifact, {"schema", "version", "status", "in_sync", "difference_count", "canonical", "content_hash", "advisory"}, "sync artifact")
    if artifact.get("schema") != ARTIFACT_SCHEMA or artifact.get("version") != VERSION:
        raise ValueError("unsupported sync artifact schema/version")
    canonical = artifact.get("canonical")
    if not isinstance(canonical, dict):
        raise ValueError("sync artifact canonical payload is required")
    _only(canonical, {"schema", "version", "source_hashes", "comparison_policy", "provider_fingerprint", "differences"}, "sync canonical payload")
    if canonical.get("schema") != SEMANTIC_SCHEMA or canonical.get("version") != VERSION:
        raise ValueError("unsupported sync semantic schema/version")
    if canonical.get("provider_fingerprint") != PROVIDER_FINGERPRINT:
        raise ValueError("sync provider fingerprint mismatch")
    source_hashes = canonical.get("source_hashes")
    if not isinstance(source_hashes, dict):
        raise ValueError("sync source hashes are required")
    _only(source_hashes, {"project_sha256", "pcb_sha256", "schematic_documents_sha256", "project_options_hash"}, "sync source hashes")
    if not all(_SHA.fullmatch(_string(source_hashes, key)) for key in ("project_sha256", "pcb_sha256", "project_options_hash")):
        raise ValueError("sync source hashes must be qualified lowercase SHA-256")
    schematic_hashes = source_hashes.get("schematic_documents_sha256")
    if not isinstance(schematic_hashes, list) or not schematic_hashes:
        raise ValueError("at least one schematic-document hash is required")
    if any(not isinstance(value, str) or not _SHA.fullmatch(value) for value in schematic_hashes):
        raise ValueError("schematic-document hashes must be qualified lowercase SHA-256")
    if schematic_hashes != sorted(schematic_hashes):
        raise ValueError("schematic-document hashes are not deterministically ordered")
    if canonical.get("comparison_policy") != COMPARISON_POLICY:
        raise ValueError("sync comparison policy mismatch")
    differences = canonical.get("differences")
    if not isinstance(differences, list):
        raise ValueError("sync canonical differences are required")
    prior: str | None = None
    seen: set[str] = set()
    for difference in differences:
        if not isinstance(difference, dict):
            raise ValueError("sync canonical difference must be an object")
        _only(difference, {"difference_id", "kind", "fields"}, "sync canonical difference")
        identity = _string(difference, "difference_id")
        if not re.fullmatch(r"[0-9a-f]{64}", identity) or identity in seen:
            raise ValueError("sync difference IDs must be unique lowercase SHA-256 hex")
        if prior is not None and prior > identity:
            raise ValueError("sync canonical differences are not deterministically ordered")
        prior = identity; seen.add(identity); _string(difference, "kind")
        fields = difference.get("fields")
        if not isinstance(fields, dict):
            raise ValueError("sync difference fields are required")
        _only(fields, {"object_kind", "descriptor", "values", "valid_update_source", "valid_update_target"}, "sync difference fields")
        _string(fields, "object_kind"); _string(fields, "descriptor")
        if not isinstance(fields.get("values"), dict):
            raise ValueError("sync semantic field values must be an object")
        if not isinstance(fields.get("valid_update_source"), bool) or not isinstance(fields.get("valid_update_target"), bool):
            raise ValueError("sync update-validity fields must be booleans")
    _portable_pre_hash(canonical)
    actual = qualified_hash(canonical)
    if artifact.get("content_hash") != actual:
        raise ValueError(f"sync content hash mismatch: the supplied content_hash is not {actual}")
    count = artifact.get("difference_count")
    in_sync = artifact.get("in_sync")
    if not isinstance(count, int) or isinstance(count, bool) or not isinstance(in_sync, bool):
        raise ValueError("sync derived status/count types are invalid")
    if count != len(differences) or in_sync != (count == 0) or artifact.get("status") != ("in-sync" if in_sync else "out-of-sync"):
        raise ValueError("sync derived status/count mismatch")
    if not isinstance(artifact.get("advisory"), dict):
        raise ValueError("sync advisory envelope is required")
    return artifact


def _kind(value: Any) -> Any:
    """Altium's difference kind without the enum prefix (``eDifference_ExtraComponent`` -> ``ExtraComponent``)."""
    return value.removeprefix("eDifference_") if isinstance(value, str) else value


def _file_name(value: Any) -> Any:
    return value.replace("\\", "/").rsplit("/", 1)[-1] if isinstance(value, str) and value else value


def differences(canonical: dict[str, Any]) -> list[dict[str, Any]]:
    """The hashed differences as agents read them: no enum prefixes, no per-row constants, no false flags."""
    rows = []
    for item in canonical.get("differences") or []:
        fields = item.get("fields") or {}
        row = {"difference_id": item.get("difference_id"), "kind": _kind(item.get("kind")), "descriptor": fields.get("descriptor")}
        if fields.get("values"):
            row["values"] = deepcopy(fields["values"])
        row.update({key: True for key in ("valid_update_source", "valid_update_target") if fields.get(key) is True})
        rows.append(row)
    return rows


def public_advisory(advisory: dict[str, Any]) -> dict[str, Any]:
    """The host's advisory envelope without host paths or native object pointers (file names instead)."""
    result: dict[str, Any] = {}
    for key, value in advisory.items():
        if key in ("project_path", "pcb_path"):
            result[key.removesuffix("_path")] = _file_name(value)
        elif key == "native_differences" and isinstance(value, list):
            result[key] = [{name: (_kind(item) if name == "kind" else item) for name, item in row.items()
                            if name not in ("object_address", "object_kind")} if isinstance(row, dict) else row for row in value]
        elif key == "native_report" and isinstance(value, dict):
            result[key] = {**{name: item for name, item in value.items() if name != "path"},
                           **({"file": _file_name(value["path"])} if value.get("path") else {})}
        elif key == "schematic_documents" and isinstance(value, list):
            result[key] = [{**{name: deepcopy(item) for name, item in row.items() if name != "path"},
                            **({"file": _file_name(row["path"])} if row.get("path") else {})}
                           if isinstance(row, dict) else deepcopy(row) for row in value]
        else:
            result[key] = deepcopy(value)
    return result


def replay(artifact: dict[str, Any]) -> dict[str, Any]:
    """Verify and replay; ``canonical`` stays exactly as hashed, ``differences``/``advisory`` are the readable view."""
    verified = verify(artifact)
    return {
        "status": "replayed",
        "content_hash": verified["content_hash"],
        "in_sync": verified["in_sync"],
        "difference_count": verified["difference_count"],
        "differences": differences(verified["canonical"]),
        "canonical": deepcopy(verified["canonical"]),
        "advisory": public_advisory(verified["advisory"]),
        "cache_hit": True,
        "altium_object_model_access": False,
        "authority": "independent Python verification of portable sync artifact replay",
    }


def load(path: str | Path) -> dict[str, Any]:
    value = json.loads(Path(path).read_text(encoding="utf-8-sig"))
    if not isinstance(value, dict):
        raise ValueError("sync artifact must be a JSON object")
    return value


def dump(path: str | Path, value: dict[str, Any]) -> None:
    target = Path(path); target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
