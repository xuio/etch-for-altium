"""Tests never see the developer's own etch setup (conftest ``_isolated_user_config``).

Without the isolation, ``load_settings()`` read ``~/.config/etch/config.json`` (mode, url, token, CA)
and the user's ``ETCH_*`` shell variables, so outcomes depended on the machine running the suite.
"""

import os
import subprocess
import sys
from pathlib import Path

import pytest

from etch_for_altium import etch_daily, etch_platform

USER_SCOPE = ("ETCH_MODE", "ETCH_URL", "ETCH_TOKEN_FILE", "ETCH_HMAC_SECRET_FILE", "ETCH_CA_FILE",
              "ETCH_HOST_WORK_ROOT", "ETCH_INSTANCE")


def _inside(path: Path, root: Path) -> bool:
    return Path(path).resolve().is_relative_to(root.resolve())


def test_load_settings_reads_an_empty_temp_config(tmp_path_factory):
    base = tmp_path_factory.getbasetemp()
    settings = etch_daily.load_settings()
    assert _inside(settings.config_path, base)
    assert not settings.config_path.exists()
    assert _inside(settings.state_dir, base)
    assert (settings.url, settings.token_file, settings.hmac_secret_file, settings.ca_file) == (None, None, None, None)
    assert settings.host_work_root == etch_daily.DEFAULT_HOST_WORK_ROOT.rstrip("\\/")
    assert settings.mode_reason.startswith("default")
    assert _inside(etch_platform.config_dir(), base)


def test_user_shell_variables_are_cleared():
    assert [name for name in USER_SCOPE if name in os.environ] == []


def test_isolation_is_per_test(tmp_path_factory):
    first = etch_daily.load_settings().config_path
    assert first.parent.name.startswith("etch-user")


def test_a_test_sets_its_own_mode_explicitly(monkeypatch):
    monkeypatch.setenv("ETCH_MODE", "local")
    assert etch_daily.load_settings().mode == "local"


def test_child_processes_inherit_the_isolated_config(tmp_path_factory):
    code = "from etch_for_altium import etch_daily; s = etch_daily.load_settings(); print(s.config_path); print(s.url)"
    env = {**os.environ, "PYTHONPATH": os.pathsep.join(filter(None, (str(Path(__file__).parents[1] / "src"),
                                                                       os.environ.get("PYTHONPATH"))))}
    out = subprocess.run([sys.executable, "-c", code], env=env, text=True, capture_output=True, check=True).stdout.split("\n")
    assert _inside(Path(out[0]), tmp_path_factory.getbasetemp())
    assert out[1] == "None"


@pytest.mark.parametrize("name", ["ETCH_CONFIG", "ETCH_STATE_DIR"])
def test_the_temp_paths_are_set(name, tmp_path_factory):
    assert _inside(Path(os.environ[name]), tmp_path_factory.getbasetemp())
