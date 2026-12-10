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


# --- overlay pairing (VM-BUILD-SILENT2): the overlay's latest "Pair etch <sha>" commit must name this tree's
# HEAD or an ancestor of it; a stale pair otherwise only shows up as a host compiler error (CS0535).
import subprocess

import pytest


def _git(repo: Path, *args: str) -> str:
    return subprocess.run(["git", "-C", str(repo), *args], check=True, capture_output=True, text=True).stdout.strip()


def _repo(path: Path) -> Path:
    path.mkdir(parents=True, exist_ok=True)
    _git(path, "init", "-q")
    _git(path, "config", "user.email", "t@example.invalid")
    _git(path, "config", "user.name", "t")
    return path


def _commit(repo: Path, subject: str) -> str:
    _git(repo, "commit", "-q", "--allow-empty", "-m", subject)
    return _git(repo, "rev-parse", "HEAD")


def _pair(tmp_path: Path) -> tuple[Path, Path, str, str]:
    tree, overlay = _repo(tmp_path / "etch"), _repo(tmp_path / "priv")
    old = _commit(tree, "old")
    new = _commit(tree, "new")
    return tree, overlay, old, new


def test_overlay_pair_equal_or_ancestor_passes(tmp_path, monkeypatch):
    monkeypatch.delenv("ETCH_OVERLAY_PAIR_CHECK", raising=False)
    tree, overlay, old, new = _pair(tmp_path)
    _commit(overlay, f"Pair etch {old[:8]}")
    _commit(overlay, "Overlay: a later fix")        # the latest Pair commit counts, not HEAD's subject
    assert etch_ops.check_overlay_pair(overlay, tree) == old[:8]
    _commit(overlay, f"Pair etch {new[:8]}")
    assert etch_ops.check_overlay_pair(overlay, tree) == new[:8]


def test_overlay_pair_mismatch_fails_fast(tmp_path, monkeypatch):
    monkeypatch.delenv("ETCH_OVERLAY_PAIR_CHECK", raising=False)
    tree, overlay, old, new = _pair(tmp_path)
    _git(tree, "checkout", "-q", old)                 # tree older than the overlay's pair (REPLAY7 case)
    _commit(overlay, f"Pair etch {new[:8]}")
    with pytest.raises(etch_ops.OverlayPairMismatch, match="OVERLAY_PAIR_MISMATCH") as info:
        etch_ops.check_overlay_pair(overlay, tree)
    assert new[:8] in str(info.value) and old[:8] in str(info.value)
    _commit(overlay, "Pair etch 0123abcd")            # unknown to the tree (not fetched / other history)
    with pytest.raises(etch_ops.OverlayPairMismatch, match="0123abcd"):
        etch_ops.check_overlay_pair(overlay, tree)
    monkeypatch.setenv("ETCH_OVERLAY_PAIR_CHECK", "0")  # explicit override
    assert etch_ops.check_overlay_pair(overlay, tree) is None


def test_overlay_pair_unknown_is_skipped(tmp_path, monkeypatch):
    monkeypatch.delenv("ETCH_OVERLAY_PAIR_CHECK", raising=False)
    tree, overlay, _old, _new = _pair(tmp_path)
    _commit(overlay, "no pair line yet")
    assert etch_ops.check_overlay_pair(overlay, tree) is None          # no Pair commit: nothing to check
    plain = tmp_path / "plain"
    plain.mkdir()
    assert etch_ops.check_overlay_pair(plain, tree) is None            # overlay not a git checkout


def test_archive_refuses_stale_overlay_before_packing(tmp_path, monkeypatch):
    monkeypatch.delenv("ETCH_OVERLAY_PAIR_CHECK", raising=False)
    tree, overlay, old, new = _pair(tmp_path)
    _git(tree, "checkout", "-q", old)
    _commit(overlay, f"Pair etch {new[:8]}")
    monkeypatch.setattr(etch_ops, "re_overlay_root", lambda: overlay)
    monkeypatch.setattr(etch_ops, "_overlay_pair_tree", lambda: tree)
    archive = tmp_path / "a.tar.gz"
    with pytest.raises(etch_ops.OverlayPairMismatch):
        etch_ops._dev_archive(archive)
    assert not archive.exists()
