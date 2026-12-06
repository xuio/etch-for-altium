"""`etch setup` treats the plugin as up to date only when Altium's ExtensionsRegistry.xml loads the release its
install receipt names: after `etch dev install` (registry on a dev build, receipt unchanged) the release installer
must switch Altium back. `etch doctor` on the host shows the same comparison."""
import zipfile
from pathlib import Path

from etch_for_altium import etch_setup
from etch_for_altium import etch_product as product
from test_etch_setup import _args, _zip, fake_altium, windows  # noqa: F401 (fixtures)


def _registry(extensions: Path, path: str | None) -> Path:
    item = "" if path is None else f'<Item HRID="{product.PLUGIN_HRID}" Guid="x"><Path>{path}</Path><Status>0</Status></Item>'
    registry = extensions / "ExtensionsRegistry.xml"
    registry.write_text(f'<?xml version="1.0" encoding="utf-8"?><Extensions><Item HRID="Other"><Path>C:\\o</Path></Item>'
                        f'{item}</Extensions>', encoding="utf-8")
    return registry


def _installed(fake_altium, monkeypatch, tmp_path, active: str | None):
    archive = _zip(fake_altium)
    manifest, _ = etch_setup.verify_package(archive)
    extensions = Path(etch_setup.detect_altium(fake_altium.builds)[0].extension_root)
    release = tmp_path / "Etch.Plugin-releases" / "20261205-042206-fb8d5f4f5bb0"
    release.mkdir(parents=True)
    with zipfile.ZipFile(archive) as package:                         # the installed release holds this package
        for name, relative in etch_setup.INSTALLED_PAYLOAD.items():
            if relative in package.namelist():
                (release / name).write_bytes(package.read(relative))
    registry = _registry(extensions, str(release) if active == "release" else active)
    receipt = {"status": "installed", "dll_sha256": manifest["files"][f"bin/{product.PLUGIN_DLL}"]["sha256"],
               "extension_root": str(release), "registry_path": str(registry)}
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: receipt)
    return archive, release, registry, receipt


def _run(archive, fake_altium):
    calls, lines = [], []
    result = etch_setup.setup(_args(altium="26", plugin_zip=str(archive)), log=lines.append, builds=fake_altium.builds,
                              running=False, admin=True,
                              script_runner=lambda script, arguments: calls.append(script.name) or {"status": "installed"})
    return result, calls, lines


def test_setup_reinstalls_when_altium_loads_a_dev_build(fake_altium, monkeypatch, tmp_path):
    archive, release, _, _ = _installed(fake_altium, monkeypatch, tmp_path,
                                        "C:\\ProgramData\\Altium\\x\\Etch.Plugin-releases\\etch-dev-20261205-051913-3fbe54e5a44c")
    result, calls, lines = _run(archive, fake_altium)
    assert Path(product.INSTALL_SCRIPT).name in calls                     # registered again, as --force would
    assert result["plugin_registration"]["active"].endswith("etch-dev-20261205-051913-3fbe54e5a44c")
    assert any("not the installed release" in line for line in lines)
    assert not any("already installed" in line for line in lines)


def test_setup_reinstalls_when_altium_has_no_etch_entry(fake_altium, monkeypatch, tmp_path):
    archive, *_ = _installed(fake_altium, monkeypatch, tmp_path, None)
    _, calls, _ = _run(archive, fake_altium)
    assert Path(product.INSTALL_SCRIPT).name in calls


def test_setup_skips_when_altium_loads_the_installed_release(fake_altium, monkeypatch, tmp_path):
    archive, *_ = _installed(fake_altium, monkeypatch, tmp_path, "release")
    result, calls, lines = _run(archive, fake_altium)
    assert Path(product.INSTALL_SCRIPT).name not in calls and "plugin_registration" not in result
    assert any("already installed" in line for line in lines)


def test_setup_keeps_the_receipt_decision_when_the_registry_is_unreadable(fake_altium, monkeypatch, tmp_path):
    archive, _, registry, _ = _installed(fake_altium, monkeypatch, tmp_path, "release")
    registry.write_text("<Extensions><Item", encoding="utf-8")
    _, calls, lines = _run(archive, fake_altium)
    assert Path(product.INSTALL_SCRIPT).name not in calls
    assert any("cannot check which etch build Altium loads" in line for line in lines)


def test_registered_plugin_reads_only_the_etch_entry(tmp_path):
    assert etch_setup.registered_plugin(_registry(tmp_path, "C:\\R\\a")) == ("C:\\R\\a", "")
    assert etch_setup.registered_plugin(_registry(tmp_path, None))[0] == ""
    assert etch_setup.registered_plugin(tmp_path / "missing.xml")[0] is None
    twice = tmp_path / "ExtensionsRegistry.xml"
    twice.write_text(f'<Extensions><Item HRID="{product.PLUGIN_HRID}"><Path>C:\\a</Path></Item>'
                     f'<Item HRID="{product.PLUGIN_HRID}"><Path>C:\\b</Path></Item></Extensions>')
    assert etch_setup.registered_plugin(twice)[0] is None                 # ambiguous: not a guess


def test_doctor_row_compares_receipt_and_active_registration(tmp_path):
    receipt = {"status": "installed", "extension_root": "C:\\PD\\Etch.Plugin-releases\\rel",
               "registry_path": str(_registry(tmp_path, "c:\\pd\\etch.plugin-releases\\REL\\"))}
    assert etch_setup.plugin_registration_check(receipt)[0] == "ok"
    _registry(tmp_path, "C:\\PD\\Etch.Plugin-releases\\etch-dev-1")
    status, check, detail, hint = etch_setup.plugin_registration_check(receipt)
    assert (status, check) == ("warn", "registration") and "etch-dev-1" in detail and "etch setup" in hint
    assert etch_setup.plugin_registration_check({}) is None
    (tmp_path / "ExtensionsRegistry.xml").unlink()
    assert etch_setup.plugin_registration_check(receipt) is None          # unreadable: no row, no guess
