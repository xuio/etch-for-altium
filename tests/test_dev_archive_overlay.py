"""The dev deploy archive (remote and local mode share _dev_archive) stages the private overlay when present."""
from __future__ import annotations

import tarfile
from pathlib import Path

from etch_for_altium import etch_ops


def _names(archive: Path) -> set[str]:
    with tarfile.open(archive) as tar:
        return set(tar.getnames())


def test_archive_includes_overlay_when_found(tmp_path, monkeypatch):
    overlay = tmp_path / "tools"
    (overlay / "etch-re-overlay" / "src").mkdir(parents=True)
    (overlay / "etch-re-overlay" / "src" / "X.Re.cs").write_text("// overlay", encoding="utf-8")
    for sub in ("plugin", "provider-data"):
        (overlay / "etch-re-overlay" / sub).mkdir()
        (overlay / "etch-re-overlay" / sub / "Y.cs").write_text("// overlay", encoding="utf-8")
    (overlay / "etch-re-overlay" / "tests").mkdir()
    (overlay / "etch-re-overlay" / "tests" / "test_x.py").write_text("", encoding="utf-8")
    (overlay / "etch-overlay.props").write_text("<Project/>", encoding="utf-8")
    monkeypatch.setattr(etch_ops, "re_overlay_root", lambda: overlay)
    archive = tmp_path / "a.tar.gz"
    etch_ops._dev_archive(archive)
    names = _names(archive)
    assert "etch-overlay/etch-overlay.props" in names
    assert "etch-overlay/etch-re-overlay/src/X.Re.cs" in names
    assert "etch-overlay/etch-re-overlay/plugin/Y.cs" in names
    assert "etch-overlay/etch-re-overlay/provider-data/Y.cs" in names
    assert not any(n.startswith("etch-overlay/etch-re-overlay/tests") for n in names)


def test_archive_is_public_without_overlay(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_ops, "re_overlay_root", lambda: None)
    archive = tmp_path / "a.tar.gz"
    etch_ops._dev_archive(archive)
    assert not any(n.startswith("etch-overlay") for n in _names(archive))


def _overlay_dir(root: Path) -> Path:
    (root / "etch-re-overlay" / "src").mkdir(parents=True)
    (root / "etch-re-overlay" / "config").mkdir()
    (root / "etch-re-overlay" / "config" / "native-bindings.re.json").write_text("{}", encoding="utf-8")
    (root / "etch-overlay.props").write_text("<Project />", encoding="utf-8")
    return root


def test_overlay_dir_env_names_the_overlay_anywhere(tmp_path, monkeypatch):
    overlay = _overlay_dir(tmp_path / "elsewhere")
    monkeypatch.setenv("ETCH_OVERLAY_DIR", str(overlay))
    monkeypatch.delenv("ETCH_RE_OVERLAY_DISCOVERY", raising=False)
    assert etch_ops.re_overlay_root() == overlay.resolve()
    monkeypatch.setenv("ETCH_RE_OVERLAY_DISCOVERY", "0")
    assert etch_ops.re_overlay_root() is None


def test_overlay_dir_env_without_overlay_is_a_public_build(tmp_path, monkeypatch):
    monkeypatch.setenv("ETCH_OVERLAY_DIR", str(tmp_path))
    monkeypatch.delenv("ETCH_RE_OVERLAY_DISCOVERY", raising=False)
    assert etch_ops.re_overlay_root() is None
