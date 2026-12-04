"""ETCH_RE_OVERLAY_ROOT lets non-checkout installs (pip/wheel/zip) find the private legacy names; a failing load
does not leave a half-loaded module behind."""
from __future__ import annotations

import sys

import pytest

from etch_for_altium import legacy_overlay


@pytest.fixture
def clean_module(monkeypatch):
    saved = sys.modules.pop(legacy_overlay.MODULE, None)
    monkeypatch.delenv("ETCH_RE_OVERLAY_DISCOVERY", raising=False)
    yield
    sys.modules.pop(legacy_overlay.MODULE, None)
    if saved is not None:
        sys.modules[legacy_overlay.MODULE] = saved


def test_explicit_root_is_used_without_props(tmp_path, monkeypatch, clean_module):
    (tmp_path / "python").mkdir()
    (tmp_path / "python" / "legacy_names.py").write_text("MARKER = 'explicit'\n", encoding="utf-8")
    monkeypatch.setenv("ETCH_RE_OVERLAY_ROOT", str(tmp_path))
    module = legacy_overlay.load()
    assert module is not None and module.MARKER == "explicit"


def test_explicit_root_without_file_is_public(tmp_path, monkeypatch, clean_module):
    monkeypatch.setenv("ETCH_RE_OVERLAY_ROOT", str(tmp_path))
    assert legacy_overlay.load() is None


def test_failed_load_is_not_cached(tmp_path, monkeypatch, clean_module):
    (tmp_path / "python").mkdir()
    (tmp_path / "python" / "legacy_names.py").write_text("raise RuntimeError('broken')\n", encoding="utf-8")
    monkeypatch.setenv("ETCH_RE_OVERLAY_ROOT", str(tmp_path))
    with pytest.raises(RuntimeError):
        legacy_overlay.load()
    assert legacy_overlay.MODULE not in sys.modules
