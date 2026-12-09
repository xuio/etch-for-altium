"""Write-if-changed for generated, tracked files: a generator rerun with identical output leaves the file (and its
mtime) untouched, so mtime-based staleness checks (e.g. tests/providerdata_cli.py) never see a false rebuild."""
from __future__ import annotations

from pathlib import Path


def write_if_changed(path: Path, content: str, *, newline: str | None = None) -> bool:
    """Write `content` (UTF-8) to `path` only when the bytes on disk differ; returns True when it wrote."""
    path = Path(path)
    data = content.encode("utf-8") if newline is None else content.replace("\n", newline).encode("utf-8")
    if path.is_file() and path.read_bytes() == data:
        return False
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return True
