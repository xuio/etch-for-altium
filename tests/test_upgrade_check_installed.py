"""`etch upgrade check` from an installed etch (installer or wheel), not only from a source checkout.

The canary fixtures ship as package data. These tests lay out an installed package without the source tree
(package data under etch_for_altium/_data, no etch pyproject above the module) and prove the fixtures resolve
from it, the preflight passes up to the point that needs a live host, and the run says which plugin it confirms.
The built wheel itself is checked in test_etch_resources (its _data equals etch_resources.SHIPPED).
"""
from __future__ import annotations

import shutil
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_daily, etch_platform, etch_resources, etch_site, etch_upgrade

ROOT = Path(__file__).resolve().parents[1]


@pytest.fixture
def installed(tmp_path, monkeypatch):
    """An installed etch: every SHIPPED file as package data, no source checkout reachable."""
    package = tmp_path / "site-packages" / "etch_for_altium"
    for relative in etch_resources.SHIPPED:
        target = package / etch_resources.DATA_DIR / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(ROOT / relative, target)
    monkeypatch.setattr(etch_resources, "TOOL_ROOT", tmp_path / "no-checkout")
    monkeypatch.setattr(etch_resources.resources, "files", lambda name: package)
    assert etch_resources.source_checkout() is None
    return package


@pytest.fixture
def inputs(tmp_path, monkeypatch):
    """The four site canary inputs present (they are site files, never shipped)."""
    env = {}
    for key, variable in etch_upgrade.CANARY_INPUTS.items():
        path = tmp_path / f"{key}.bin"
        path.write_bytes(b"x")
        env[variable] = str(path)
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    monkeypatch.setattr(etch_platform, "find_tool", lambda name: "/usr/bin/" + name)
    return env


def test_every_canary_fixture_is_shipped():
    assert set(etch_upgrade.FIXTURES) <= set(etch_resources.SHIPPED)
    assert f"{etch_upgrade.NODEMCU}/LICENSE.upstream" in etch_resources.SHIPPED      # the board's MIT notice


def test_installed_etch_resolves_every_canary_fixture_from_the_package(installed):
    for relative in etch_upgrade.FIXTURES:
        found = etch_upgrade.fixture(relative)
        assert found.is_relative_to(installed / etch_resources.DATA_DIR), relative
        assert found.read_bytes() == (ROOT / relative).read_bytes(), relative


def test_installed_preflight_passes_up_to_the_live_host(installed, inputs):
    etch_upgrade.preflight(inputs, local=True)                                        # on the Altium machine
    etch_upgrade.preflight(dict(inputs, ETCH_HOST_SSH="cad@host"), local=False)       # remote client


def test_installed_preflight_needs_no_site_file(installed, monkeypatch):
    """Zero-config: without the site inputs the self test still runs (only the extended canary is skipped)."""
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    etch_upgrade.preflight({}, local=True)
    etch_upgrade.preflight({}, local=False)                                             # no ssh target needed either
    assert len(etch_upgrade.extended_inputs_missing({})) == len(etch_upgrade.CANARY_INPUTS)


def test_a_damaged_install_names_the_missing_fixture(installed, inputs):
    board = installed / etch_resources.DATA_DIR / "fixtures/open-source/nodemcu-devkit/NODEMCU_ESP12.PcbDoc"
    assert board.is_relative_to(installed)                                              # never the checkout's copy
    board.unlink()
    with pytest.raises(etch_upgrade.UpgradeCanaryFixturesMissing) as caught:
        etch_upgrade.preflight(inputs, local=True)
    assert etch_cli._error_code(caught.value) == "UPGRADE_CANARY_FIXTURES_MISSING"
    assert "NODEMCU_ESP12.PcbDoc" in str(caught.value) and "nothing was staged" in str(caught.value)
    assert "reinstall etch" in etch_daily.error_hint(caught.value)


def test_no_installed_case_asks_for_a_source_checkout():
    text = (ROOT / "src" / "etch_for_altium" / "etch_upgrade.py").read_text(encoding="utf-8")
    assert "UPGRADE_CHECK_NEEDS_SOURCE" not in text and "source_checkout() is None:\n        raise" not in text


def test_installed_run_says_it_confirms_the_loaded_release(installed, tmp_path, monkeypatch):
    from test_etch_upgrade import FakeBridge, _stub_cases
    _stub_cases(monkeypatch)
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    lines: list[str] = []
    summary = etch_upgrade.check(FakeBridge(), tmp_path / "state", lines.append, env={})
    assert summary["status"] == "passed" and summary["mode"]["mode"] == "installed"
    assert "installed mode" in lines[0] and "installed release" in lines[0] and "nothing is built" in lines[0]


def test_source_checkout_mode_is_unchanged_and_says_so():
    mode = etch_upgrade.describe_mode()
    assert mode["mode"] == "source" and str(ROOT) in mode["fixtures"] and "etch dev install" in mode["plugin"]
    assert etch_upgrade.fixture(etch_upgrade.POSE_MATRIX) == ROOT / etch_upgrade.POSE_MATRIX


def test_cli_runs_the_preflight_before_connecting(installed, monkeypatch, capsys):
    (installed / etch_resources.DATA_DIR / etch_upgrade.DXF).unlink()

    def no_bridge(args):
        raise AssertionError("connected before the preflight")
    monkeypatch.setattr(etch_cli, "_bridge", no_bridge)
    assert etch_cli.main(["upgrade", "check"]) != 0
    assert "UPGRADE_CANARY_FIXTURES_MISSING" in capsys.readouterr().err


def test_cli_rejects_an_unknown_family_before_connecting(installed, monkeypatch, capsys):
    def no_bridge(args):
        raise AssertionError("connected before the family check")
    monkeypatch.setattr(etch_cli, "_bridge", no_bridge)
    assert etch_cli.main(["upgrade", "check", "--family", "nope"]) != 0
    assert "UPGRADE_CHECK_UNKNOWN_FAMILY" in capsys.readouterr().err


def test_an_installed_run_writes_nothing_into_the_cwd(installed, tmp_path, monkeypatch, tmp_path_factory):
    """The qualification record's local fallback is %ProgramData%\\Etch\\Plugin\\upgrade-gate; without PROGRAMDATA on
    macOS/Linux that is the RELATIVE path ``C:\\ProgramData/...`` and landed in the checkout. conftest sets PROGRAMDATA."""
    from test_etch_upgrade import FakeBridge, _stub_cases
    _stub_cases(monkeypatch)
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    monkeypatch.setenv("ETCH_MODE", "local")        # local mode: the record goes beside the plugin's canary receipt
    cwd = tmp_path / "cwd"
    cwd.mkdir()
    monkeypatch.chdir(cwd)
    summary = etch_upgrade.check(FakeBridge(), tmp_path / "state", lambda line: None, env={})
    assert list(cwd.iterdir()) == []
    if summary["record"]["written"]:
        assert Path(summary["record"]["path"]).resolve().is_relative_to(tmp_path_factory.getbasetemp().resolve())
