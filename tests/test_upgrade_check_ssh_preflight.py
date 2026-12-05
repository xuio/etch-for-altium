"""A remote `etch upgrade check` hashes Altium's executable and the native STEP/IPC modules over a developer ssh
target. The preflight refuses at once, before anything is staged, when that target (or `ssh`) is missing, with a
product code and a hint naming ETCH_HOST_SSH; the pose step raises the same code instead of a raw ValueError."""
from __future__ import annotations

from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_daily, etch_dialogs, etch_platform, etch_site, etch_upgrade


@pytest.fixture
def inputs(tmp_path, monkeypatch):
    """All four canary inputs present, no ssh target anywhere."""
    env = {}
    for key, variable in etch_upgrade.CANARY_INPUTS.items():
        path = tmp_path / f"{key}.bin"
        path.write_bytes(b"x")
        env[variable] = str(path)
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    monkeypatch.setattr(etch_platform, "find_tool", lambda name: "/usr/bin/" + name)
    return env


def test_remote_preflight_refuses_without_an_ssh_target(inputs):
    with pytest.raises(etch_upgrade.UpgradeHostSshMissing) as caught:
        etch_upgrade.preflight(inputs, local=False)
    assert etch_cli._error_code(caught.value) == "UPGRADE_HOST_SSH_MISSING"
    assert "ETCH_HOST_SSH" in str(caught.value) and "nothing was staged" in str(caught.value)
    assert "ETCH_HOST_SSH" in etch_daily.error_hint(caught.value)


def test_remote_preflight_refuses_without_the_ssh_client(inputs, monkeypatch):
    monkeypatch.setattr(etch_platform, "find_tool", lambda name: None)
    with pytest.raises(etch_upgrade.UpgradeHostSshMissing) as caught:
        etch_upgrade.preflight(dict(inputs, ETCH_HOST_SSH="cad@host"), local=False)
    assert "`ssh` is not on PATH" in str(caught.value)


def test_preflight_passes_with_an_ssh_target_or_in_local_mode(inputs):
    etch_upgrade.preflight(dict(inputs, ETCH_HOST_SSH="cad@host"), local=False)
    etch_upgrade.preflight(inputs, local=True)


def test_missing_canary_inputs_and_ssh_are_named_together(monkeypatch):
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    monkeypatch.setattr(etch_platform, "find_tool", lambda name: "/usr/bin/" + name)
    with pytest.raises(etch_upgrade.UpgradeCanaryInputsMissing) as caught:
        etch_upgrade.preflight({}, local=False)
    assert "ETCH_CANARY_STEP" in str(caught.value) and "ETCH_HOST_SSH" in str(caught.value)
    assert "ETCH_HOST_SSH" in etch_daily.error_hint(caught.value)


def test_pose_runtime_binding_raises_the_product_code_not_a_raw_valueerror(monkeypatch, tmp_path):
    def no_target(command, timeout=90):
        raise ValueError("no developer ssh target")
    monkeypatch.setattr(etch_dialogs, "_ssh", no_target)
    with pytest.raises(etch_upgrade.UpgradeHostSshMissing) as caught:
        etch_upgrade.runtime_binding({}, [], tmp_path / "binding.json")
    assert caught.value.code == "UPGRADE_HOST_SSH_MISSING" and "ETCH_HOST_SSH" in str(caught.value)


def test_failed_step_lines_carry_the_product_code():
    text = Path(etch_upgrade.__file__).read_text(encoding="utf-8")
    assert "getattr(error, 'code', None) or type(error).__name__" in text
