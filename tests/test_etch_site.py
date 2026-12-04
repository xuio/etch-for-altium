"""Site defaults live outside the tool tree: env > config > site file > clear failure (docs/STANDALONE.md)."""

import json

import pytest

from etch_for_altium import etch_daily, etch_site, etch_upgrade
from etch_for_altium.library_quality import _local_reference_exists


def _env(tmp_path, site=None, config=None, **extra):
    env = {"ETCH_CONFIG": str(tmp_path / "config.json"), "ETCH_SITE_FILE": str(tmp_path / "site" / "etch-site.json")}
    if site is not None:
        (tmp_path / "site").mkdir(exist_ok=True)
        (tmp_path / "site" / "etch-site.json").write_text(json.dumps(site))
    if config is not None:
        (tmp_path / "config.json").write_text(json.dumps(config))
    env.update(extra)
    return env


def test_host_ssh_target_precedence_and_clear_failure(tmp_path):
    with pytest.raises(ValueError, match="ETCH_HOST_SSH"):
        etch_site.host_ssh_target(_env(tmp_path))
    assert "<user>@<host>" in etch_site.tunnel_command(_env(tmp_path))
    assert etch_site.host_ssh_target(_env(tmp_path, site={"host_ssh": "site@h"})) == "site@h"
    assert etch_site.host_ssh_target(_env(tmp_path, site={"host_ssh": "site@h"}, config={"host_ssh": "cfg@h"})) == "cfg@h"
    assert etch_site.host_ssh_target(_env(tmp_path, site={"host_ssh": "site@h"}, ETCH_HOST_SSH="env@h")) == "env@h"
    (tmp_path / "config.json").unlink()
    with pytest.raises(ValueError):  # standalone ignores the site file
        etch_site.host_ssh_target(_env(tmp_path, site={"host_ssh": "site@h"}, ETCH_STANDALONE="1"))


def test_canary_inputs_resolve_relative_to_site_file_and_fail_clearly(tmp_path):
    with pytest.raises(FileNotFoundError, match="ETCH_CANARY_SCHLIB"):
        etch_upgrade.canary_input("schlib", _env(tmp_path))
    library = tmp_path / "lib" / "a.SchLib"
    library.parent.mkdir()
    library.write_bytes(b"x")
    env = _env(tmp_path, site={"upgrade_canary": {"schlib": "../lib/a.SchLib", "step": "../lib/missing.step"}})
    assert etch_upgrade.canary_input("schlib", env) == library.resolve()
    with pytest.raises(FileNotFoundError, match="not found"):
        etch_upgrade.canary_input("step", env)
    other = tmp_path / "b.SchLib"
    other.write_bytes(b"y")
    assert etch_upgrade.canary_input("schlib", {**env, "ETCH_CANARY_SCHLIB": str(other)}) == other
    configured = _env(tmp_path, config={"upgrade_canary": {"schlib": str(other)}})
    assert etch_upgrade.canary_input("schlib", configured) == other


def test_daily_settings_take_release_paths_from_site_file(tmp_path):
    settings = etch_daily.load_settings(_env(tmp_path, site={"release_paths": ["lib"], "work_paths": ["lib/work"]}))
    assert settings.release_paths == ("lib",) and settings.work_paths == ("lib/work",)


def test_library_references_may_be_repo_relative_to_any_library_root(tmp_path):
    (tmp_path / ".git").mkdir()
    root = tmp_path / "some" / "library"
    (root / "components").mkdir(parents=True)
    (root / "components" / "c.csv").write_text("x")
    assert _local_reference_exists(root, "components/c.csv")
    assert _local_reference_exists(root, "some/library/components/c.csv")
    assert not _local_reference_exists(root, "some/library/components/missing.csv")
