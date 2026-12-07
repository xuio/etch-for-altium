"""A host library path (C:\\...) given on a Mac/Linux client stays on the host: `etch new` and `etch apply` write no
local file named after it in the working directory."""
from __future__ import annotations

import json
import sys

import pytest

from etch_for_altium import library_state
from test_etch_daily_cli import WORK, _sha, actions, env, host, run  # noqa: F401  (fixtures)

pytestmark = pytest.mark.skipif(sys.platform == "win32", reason="on a Windows client every path is a local one")


def _initialize(host):
    def handler(params):
        payload = b"native-schlib-empty"
        host.files[params["path"].lower()] = payload
        return {"status": "initialized", "path": params["path"], "library_kind": "SchLib",
                "removed_component_count": 0, "sha256": _sha(payload)}
    host.handlers["library.initialize"] = handler


def _litter(directory):
    return sorted(path.name for path in directory.iterdir())


def test_new_with_a_host_path_creates_it_on_the_host_and_writes_nothing_locally(host, env, capsys, tmp_path, monkeypatch):
    _initialize(host)
    cwd = tmp_path / "cwd"
    cwd.mkdir()
    monkeypatch.chdir(cwd)
    target = WORK + "\\new\\conn.SchLib"
    assert run(host, env, "new", target) == 0, capsys.readouterr().err
    value = json.loads(capsys.readouterr().out)
    assert actions(host) == ["library.initialize"] and host.calls[0][1]["path"] == target
    assert value["host_path"] == target and value["library"] == target
    assert _litter(cwd) == []
    assert run(host, env, "new", target) != 0                    # the host slot holds it now: refused without --overwrite
    assert "--overwrite" in capsys.readouterr().err
    assert _litter(cwd) == []


def test_apply_with_a_host_library_and_a_local_desired_writes_nothing_locally(host, env, capsys, tmp_path, monkeypatch):
    cwd = tmp_path / "cwd"
    cwd.mkdir()
    monkeypatch.chdir(cwd)
    desired = tmp_path / "bundle" / "conn.schlib.json"
    desired.parent.mkdir()
    bundle = {"schema": library_state.BUNDLE_SCHEMA, "version": library_state.VERSION, "library_kind": "SchLib",
              "resources": [], "assets": []}
    bundle["content_hash"] = library_state.content_hash(bundle)
    desired.write_text(json.dumps(bundle), encoding="utf-8")
    host.files[(WORK + "\\new\\conn.SchLib").lower()] = b"native-schlib-v1"
    code = run(host, env, "apply", WORK + "\\new\\conn.SchLib", str(desired))
    assert code == 0, capsys.readouterr().err
    assert _litter(cwd) == []
