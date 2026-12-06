"""Signed binding update for Altium builds this etch does not embed (``etch-native-bindings.json`` + ``.sig``).

Some advanced actions depend on build-specific data. For a new Altium build the plugin first resolves what it can by
itself; the rest ships as a signed data update attached to the newest etch release (Ed25519 with the update key, the
same key as the known-good Altium list). The client fetches it during ``etch update check``, verifies it, keeps the
newest serial and hands it to the plugin, which verifies the signature again with the key it embeds and applies only
entries for operations it already knows on exactly the running Altium build. An older or equal serial is ignored.
"""
from __future__ import annotations

import base64
import hashlib
import json
import os
from pathlib import Path
from typing import Any, Mapping

from . import ed25519_verify

ASSET = "etch-native-bindings.json"
SIGNATURE = ASSET + ".sig"
SCHEMA = "org.etch.altium-native-bindings.update"
MAX_BYTES = 2 * 1024 * 1024


class BindingsError(Exception):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


def signature_bytes(raw: bytes) -> bytes:
    """A signature as released (one base64 line) or cached (64 raw bytes)."""
    if len(raw) == 64:
        return raw
    try:
        return base64.b64decode(raw.strip(), validate=True)
    except ValueError:
        return raw


def verify(data: bytes, signature: bytes, key: bytes) -> dict:
    """Parse the update after its Ed25519 signature verified with ``key``."""
    if len(data) > MAX_BYTES:
        raise BindingsError("NATIVE_BINDINGS_TOO_LARGE", "the binding update is larger than etch accepts")
    if not ed25519_verify.verify(key, data, signature):
        raise BindingsError("NATIVE_BINDINGS_SIGNATURE_INVALID", "the binding update's Ed25519 signature does not verify "
                            "with the update key shipped in this etch; it was ignored")
    try:
        doc = json.loads(data)
    except ValueError as exc:
        raise BindingsError("NATIVE_BINDINGS_INVALID", f"the binding update is not JSON: {exc}") from None
    serial = doc.get("serial") if isinstance(doc, dict) else None
    if (not isinstance(doc, dict) or doc.get("schema") != SCHEMA or doc.get("version") != 1
            or not isinstance(serial, int) or isinstance(serial, bool) or serial < 1 or not isinstance(doc.get("builds"), dict)):
        raise BindingsError("NATIVE_BINDINGS_INVALID", f"the binding update is not an {SCHEMA} version 1 document")
    return doc


def folder(env: Mapping[str, str] | None = None) -> Path:
    from . import etch_update
    return etch_update.update_dir(env) / "native-bindings"


def stored_serial(env: Mapping[str, str] | None = None) -> int:
    try:
        return int(json.loads((folder(env) / "serial.json").read_text(encoding="utf-8"))["serial"])
    except (OSError, ValueError, KeyError, TypeError):
        return 0


def accept(data: bytes, signature: bytes, key: bytes, *, env: Mapping[str, str] | None = None) -> dict:
    """Verify an update and cache it when its serial is higher than the stored one (else it is ignored)."""
    doc = verify(data, signature, key)
    stored = stored_serial(env)
    sha = hashlib.sha256(data).hexdigest()
    builds = sorted({str(build.get("altium_version")) for build in doc["builds"].values() if isinstance(build, dict)})
    if doc["serial"] <= stored:
        return {"status": "ignored", "serial": doc["serial"], "stored_serial": stored, "altium_versions": builds}
    target = folder(env)
    target.mkdir(parents=True, exist_ok=True)
    for name, body in ((ASSET, data), (SIGNATURE, signature)):
        temp = target / (name + ".tmp")
        temp.write_bytes(body)
        os.replace(temp, target / name)
    temp = target / "serial.json.tmp"
    temp.write_text(json.dumps({"serial": doc["serial"], "sha256": sha}) + "\n", encoding="utf-8")
    os.replace(temp, target / "serial.json")
    return {"status": "cached", "serial": doc["serial"], "sha256": sha, "altium_versions": builds}


def install_file(path: Path, signature_path: Path | None = None, *, key: bytes | None = None,
                 env: Mapping[str, str] | None = None) -> dict:
    """Offline install: a downloaded ``etch-native-bindings.json`` and its ``.sig`` (next to it by default)."""
    from . import etch_update
    signature_path = signature_path or Path(str(path) + ".sig")
    try:
        data = path.read_bytes()
        signature = signature_bytes(signature_path.read_bytes())
    except OSError as exc:
        raise BindingsError("NATIVE_BINDINGS_UNREADABLE", f"cannot read the binding update: {exc}") from None
    return accept(data, signature, key or etch_update.load_public_key(), env=env)


def cached(env: Mapping[str, str] | None = None) -> tuple[bytes, bytes] | None:
    try:
        return (folder(env) / ASSET).read_bytes(), signature_bytes((folder(env) / SIGNATURE).read_bytes())
    except OSError:
        return None


def push(bridge: Any, env: Mapping[str, str] | None = None) -> dict:
    """Hand the cached update to the plugin (it verifies the signature and the serial itself)."""
    item = cached(env)
    if item is None:
        return {"status": "absent"}
    data, signature = item
    return bridge.altium_compat_record({"op": "native-bindings", "bindings": {
        "data_base64": base64.b64encode(data).decode("ascii"), "signature_base64": base64.b64encode(signature).decode("ascii")}})
