"""CHURN-1: a relative `etch pull --only` path resolves against the caller's directory (ETCH_CALLER_CWD, else cwd),
never silently against a wrapper's working tree."""
from __future__ import annotations

from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_daily


def test_absolute_only_path_is_kept(monkeypatch, tmp_path):
    monkeypatch.setenv("ETCH_CALLER_CWD", str(tmp_path / "elsewhere"))
    assert etch_cli._caller_path(tmp_path / "patch.json") == tmp_path / "patch.json"


def test_relative_only_path_uses_the_caller_cwd(monkeypatch, tmp_path):
    monkeypatch.setenv("ETCH_CALLER_CWD", str(tmp_path / "caller"))
    monkeypatch.chdir(tmp_path)
    assert etch_cli._caller_path(Path("c14.patch.json")) == tmp_path / "caller" / "c14.patch.json"


def test_relative_only_path_without_caller_cwd_uses_the_process_cwd(monkeypatch, tmp_path):
    monkeypatch.delenv("ETCH_CALLER_CWD", raising=False)
    monkeypatch.chdir(tmp_path)
    assert etch_cli._caller_path(Path("c14.patch.json")) == tmp_path / "c14.patch.json"


def test_relative_caller_cwd_is_refused(monkeypatch):
    monkeypatch.setenv("ETCH_CALLER_CWD", "relative/dir")
    with pytest.raises(etch_daily.InputError) as error:
        etch_cli._caller_path(Path("c14.patch.json"))
    assert "CALLER_CWD_INVALID" in str(error.value) or getattr(error.value, "code", "") == "CALLER_CWD_INVALID"


def test_cli_resolves_pull_only_after_parsing():
    text = Path(etch_cli.__file__).read_text(encoding="utf-8")
    assert 'args.only = _caller_path(args.only)' in text
