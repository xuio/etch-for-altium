from __future__ import annotations

import hashlib
from pathlib import Path
import shutil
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


def stage_file(source: Path, root: Path, job_id: str) -> dict:
    destination = root / job_id / source.name
    destination.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(source, destination)
    return {"path": str(destination), "sha256": sha256(destination), "size": destination.stat().st_size}


def publish_file(source: Path, destination: Path, expected_sha256: str | None = None) -> dict:
    if expected_sha256 and sha256(source) != expected_sha256:
        raise ValueError("staged artifact hash changed before publish")
    destination.parent.mkdir(parents=True, exist_ok=True)
    temp = destination.with_name(destination.name + ".tmp")
    shutil.copy2(source, temp)
    temp.replace(destination)
    return {"path": str(destination), "sha256": sha256(destination), "size": destination.stat().st_size}
