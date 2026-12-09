"""Tests never see the developer's own etch setup (conftest ``_isolated_user_config``).

Without the isolation, ``load_settings()`` read ``~/.config/etch/config.json`` (mode, url, token, CA)
and the user's ``ETCH_*`` shell variables, so outcomes depended on the machine running the suite.
"""

import os
import subprocess
import sys
from pathlib import Path

import pytest

from etch_for_altium import etch_daily, etch_mcp_config, etch_platform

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


@pytest.mark.parametrize("name", ["ETCH_CONFIG", "ETCH_STATE_DIR", "ETCH_CLAUDE_DESKTOP_CONFIG"])
def test_the_temp_paths_are_set(name, tmp_path_factory):
    assert _inside(Path(os.environ[name]), tmp_path_factory.getbasetemp())


def _plant_desktop_configs(home: Path) -> None:
    """A real Claude Desktop config with a root in every per-OS spot of a (fake) home folder."""
    entry = '{"mcpServers": {"etch": {"command": "x", "env": {"ETCH_MCP_ROOTS": "/leaked/from/home"}}}}'
    for folder in (home / "Library" / "Application Support" / "Claude", home / ".config" / "Claude",
                   home / "AppData" / "Roaming" / "Claude"):
        folder.mkdir(parents=True)
        (folder / "claude_desktop_config.json").write_text(entry, encoding="utf-8")


def test_the_claude_desktop_config_is_never_the_users(tmp_path, monkeypatch, tmp_path_factory):
    """etch_mcp_config (`etch mcp install --client claude-desktop`, the `mcp roots` doctor row) reads and writes
    Claude Desktop's config in the home / app-support folder; tests get a temp file instead."""
    home = tmp_path / "home"
    _plant_desktop_configs(home)
    monkeypatch.setenv("HOME", str(home))
    monkeypatch.setenv("USERPROFILE", str(home))
    monkeypatch.delenv("XDG_CONFIG_HOME", raising=False)
    monkeypatch.delenv("APPDATA", raising=False)
    desktop = etch_mcp_config.desktop_config_path()
    assert not _inside(desktop, home)
    assert _inside(desktop, tmp_path_factory.getbasetemp())
    assert etch_mcp_config.target_path("claude-desktop") == desktop
    assert "/leaked/from/home" not in etch_mcp_config.roots_check()[2]


def test_the_desktop_override_wins_over_the_per_os_path(tmp_path):
    path = tmp_path / "desk.json"
    env = {"ETCH_CLAUDE_DESKTOP_CONFIG": str(path), "APPDATA": str(tmp_path / "Roaming"),
           "XDG_CONFIG_HOME": str(tmp_path / "xdg")}
    assert etch_mcp_config.desktop_config_path(env) == path
    assert "Claude" in etch_mcp_config.desktop_config_path({}).parts          # unset: the per-OS default


def test_the_programdata_fallback_is_a_temp_folder(tmp_path_factory, monkeypatch, tmp_path):
    """etch_platform.plugin_root() falls back to the literal ``C:\\ProgramData``: relative on macOS/Linux (a stray folder
    in the cwd), the real machine folder on Windows. Tests see a temp PROGRAMDATA instead."""
    from types import SimpleNamespace
    from etch_for_altium import etch_compat
    base = tmp_path_factory.getbasetemp()
    monkeypatch.chdir(tmp_path)
    root = etch_platform.plugin_root()
    assert root.is_absolute() and _inside(root, base)
    local = SimpleNamespace(mode="local", server_config=None, instance_id="default", state_dir=None)
    assert _inside(etch_compat.qualification_path(local), base)
