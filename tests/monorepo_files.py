"""Files the public export leaves out (export-manifest.json: host receipts, pre-rename fixtures, monorepo-only
scripts). A test that reads one calls :func:`require`, so it runs in the monorepo and skips in the public repo."""
from __future__ import annotations

from pathlib import Path

import pytest


def require(path: Path) -> Path:
    if not path.exists():
        pytest.skip(f"not in the public export: {path.name} (monorepo-only file)")
    return path
