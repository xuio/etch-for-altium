"""CLI-PATH1: `etch new <relative path>` resolves against the caller's directory (ETCH_CALLER_CWD, else cwd), as
`pull --only` does, so a wrapper that changes directory writes nothing into its own tree; and `etch pull --background`
refuses a local --bundle path before any host call (the job can only read a host bundle)."""
from __future__ import annotations

import sys

import pytest

from test_cli_host_path_litter import _initialize, _litter
from test_etch_daily_cli import WORK, actions, env, host, run  # noqa: F401  (fixtures)

pytestmark = pytest.mark.skipif(sys.platform == "win32", reason="on a Windows client every path is a local one")


def _dirs(tmp_path, monkeypatch):
    caller, runner = tmp_path / "caller", tmp_path / "runner"
    caller.mkdir()
    runner.mkdir()
    monkeypatch.chdir(runner)
    return caller, runner


def test_new_relative_path_resolves_against_the_caller_cwd(host, env, capsys, tmp_path, monkeypatch):
    _initialize(host)
    caller, runner = _dirs(tmp_path, monkeypatch)
    monkeypatch.setenv("ETCH_CALLER_CWD", str(caller))
    assert run(host, env, "new", "lib/Demo.SchLib") == 0, capsys.readouterr().err
    assert (caller / "lib" / "Demo.SchLib").is_file()
    assert _litter(runner) == []


def test_new_relative_path_without_caller_cwd_uses_the_process_cwd(host, env, capsys, tmp_path, monkeypatch):
    _initialize(host)
    caller, runner = _dirs(tmp_path, monkeypatch)
    monkeypatch.delenv("ETCH_CALLER_CWD", raising=False)
    assert run(host, env, "new", "Demo.SchLib") == 0, capsys.readouterr().err
    assert (runner / "Demo.SchLib").is_file()
    assert _litter(caller) == []


def test_new_host_path_is_not_rebased_on_the_caller_cwd(host, env, capsys, tmp_path, monkeypatch):
    _initialize(host)
    caller, runner = _dirs(tmp_path, monkeypatch)
    monkeypatch.setenv("ETCH_CALLER_CWD", str(caller))
    target = WORK + "\\new\\conn.SchLib"
    assert run(host, env, "new", target) == 0, capsys.readouterr().err
    assert host.calls[0][1]["path"] == target
    assert _litter(caller) == [] and _litter(runner) == []


@pytest.mark.parametrize("bundle", ["b.json", "bundles/b.json", "/Users/someone/b.json"])
def test_background_pull_refuses_a_local_bundle_before_any_host_call(host, env, capsys, bundle):
    assert run(host, env, "pull", WORK + "\\Bench1.SchLib", "--bundle", bundle, "--background") != 0
    err = capsys.readouterr().err
    assert "ARGUMENT_INVALID" in err and "--bundle" in err
    assert host.requests == [] and actions(host) == []


def test_background_pull_with_a_host_bundle_still_submits(host, env, capsys):
    assert run(host, env, "pull", WORK + "\\Bench1.SchLib", "--bundle", WORK + "\\b.json", "--background") == 0
    assert actions(host) == ["library.refresh"]
