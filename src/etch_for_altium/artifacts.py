from __future__ import annotations

import hashlib
from pathlib import Path
import json
import os


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def atomic_json(path: Path, payload: object) -> None:
    """Write a durable JSON sidecar without exposing a partial document."""
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(f".{path.name}.{os.getpid()}.tmp")
    temporary.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    temporary.replace(path)


def artifact_record(path: Path, *, root: Path | None = None) -> dict:
    return {
        "name": str(path.relative_to(root)) if root else path.name,
        "path": str(path),
        "size": path.stat().st_size,
        "sha256": sha256(path),
    }




def sha256_bare(value: str) -> str:
    """An expected SHA-256 in either printed form (bare hex or "sha256:" + hex, any case) as bare lower-case hex:
    the Python twin of the managed FileSha256.Bare."""
    text = value.strip()
    return (text[7:] if text[:7].lower() == "sha256:" else text).lower()


def sha256_matches(expected: str | None, actual: str | None) -> bool:
    """True when expected (either printed form, any case) names the same SHA-256 as actual (FileSha256.Matches)."""
    return expected is not None and actual is not None and len(sha256_bare(expected)) == 64 \
        and sha256_bare(expected) == sha256_bare(actual)
