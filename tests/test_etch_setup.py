"""`etch setup` / `etch uninstall` / `etch plugin package` against a FAKE Altium tree (registry rows and
Program Files mocked); `etch mcp config|install` on all three OS paths. Nothing touches a real Altium."""

import hashlib
import json
import os
import stat
import sys
import types
import zipfile
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_mcp_config, etch_platform, etch_setup
from etch_for_altium import etch_product as product
from etch_for_altium.etch_setup import SetupError


@pytest.fixture
def windows(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)


def _altium(root: Path, version: str, folder: str, guid: str) -> dict:
    programs = root / "PF" / "Vendor" / folder
    (programs / "System").mkdir(parents=True)
    (programs / product.ALTIUM_PROCESS).write_bytes(b"exe")
    (programs / "System" / "DXP.dll").write_bytes(b"dxp-" + version.encode())
    application = f"Altium\\Altium Designer {{{guid}}}"
    extensions = root / "PD" / "Altium" / f"Altium Designer {{{guid}}}" / "Extensions"
    extensions.mkdir(parents=True)
    (extensions / "ExtensionsRegistry.xml").write_text("<Extensions/>")
    return {"key": f"Altium Designer {{{guid}}}", "FullBuild": version, "Version": version,
            "ProgramsInstallPath": str(programs), "Application": application, "UniqueID": guid, "Installed": "True"}


@pytest.fixture
def fake_altium(tmp_path, monkeypatch, windows):
    monkeypatch.setenv("PROGRAMDATA", str(tmp_path / "PD"))
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "cfg" / "config.json"))
    # The setup-flow tests use older fake installs; the supported-version floor has its own tests below.
    monkeypatch.setattr(product, "ALTIUM_MINIMUM_SUPPORTED", "25.0")
    builds = [_altium(tmp_path, "25.8.1.20", "AD25", "AAAA"), _altium(tmp_path, "26.10.1.5", "AD26", "BBBB")]

    def pin():   # the release wheel pins the release zip (here: whatever _zip wrote last)
        sidecar = tmp_path / "etch-plugin.zip.sha256"
        return {"sha256": sidecar.read_text().split()[0]} if sidecar.is_file() else None
    monkeypatch.setattr(etch_setup, "release_pin", pin)
    monkeypatch.setattr(etch_setup, "runtime_facts", lambda: {"user": "PC\\alice", "session": 1,
                                                               "desktops": [{"session": 1, "user": "PC\\alice"}]})
    return types.SimpleNamespace(root=tmp_path, builds=builds)


def _build_tree(root: Path, dxp: bytes = b"dxp-26.10.1.5") -> Path:
    """A minimal tool tree with built plugin outputs (what `etch plugin package` reads)."""
    build = root / product.PLUGIN_BUILD_OUTPUT
    build.mkdir(parents=True)
    for name in product.PLUGIN_BINARIES:
        (build / name).write_bytes(name.encode())
    manifest = root / product.PLUGIN_MANIFEST_DIR
    manifest.mkdir(parents=True)
    for name in product.PLUGIN_MANIFESTS:
        (manifest / name).write_text(name)
    (root / "config").mkdir()
    (root / "config" / product.DIALOG_POLICY).write_text("{}")
    (root / "windows").mkdir()
    (root / product.INSTALL_SCRIPT).write_text("# install")
    (root / etch_setup.UNINSTALL_SCRIPT).write_text("# uninstall")
    (root / product.DIALOG_RECOVERY_SCRIPT).write_text("# dismiss")
    stamp = root / product.PLUGIN_STAMP_OUTPUT
    stamp.parent.mkdir(parents=True)
    stamp.write_text(f"DXP.dll {hashlib.sha256(dxp).hexdigest().upper()}\n")
    return root


def _args(**values):
    defaults = dict(dry_run=False, altium=None, plugin_zip=None, sha256=None, from_source=False, force=False,
                    no_start=True, wait=0.0, instance=None, remove_releases=False)
    return types.SimpleNamespace(**{**defaults, **values})


# --------------------------------------------------------------------------- detection

def test_detect_altium_from_registry_newest_first(fake_altium):
    installs = etch_setup.detect_altium(fake_altium.builds)
    assert [item.version for item in installs] == ["26.10.1.5", "25.8.1.20"]
    assert installs[0].extension_root.endswith("Extensions") and installs[0].system.endswith("System")


def test_detect_altium_scans_program_files_without_registry(fake_altium, monkeypatch):
    fake_altium.builds[0]["Application"] = ""
    env = {"PROGRAMDATA": str(fake_altium.root / "PD"), "ProgramFiles": str(fake_altium.root / "PF")}
    installs = etch_setup.detect_altium([], env)
    assert {item.source for item in installs} == {"scan"} and len(installs) == 2
    assert installs[0].extension_root is None          # two registries: ambiguous, never guessed


def test_choose_altium_flag_prompt_and_ambiguity(fake_altium):
    installs = etch_setup.detect_altium(fake_altium.builds)
    assert etch_setup.choose_altium(installs, "25").version == "25.8.1.20"
    assert etch_setup.choose_altium(installs, None, ask=lambda prompt: "2").version == "25.8.1.20"
    with pytest.raises(SetupError, match="several") as error:
        etch_setup.choose_altium(installs, None)
    assert "--altium" in error.value.hint
    with pytest.raises(SetupError, match="no Altium"):
        etch_setup.choose_altium([], None)


def test_prerequisites_name_exact_fixes(windows):
    rows = {row["check"]: row for row in etch_setup.prerequisites(from_source=True, running=True, admin=False,
                                                                     sdks=["6.0.100"], python=(3, 10))}
    assert rows["python"]["status"] == "fail" and "python.org" in rows["python"]["hint"]
    assert rows["elevation"]["status"] == "fail" and "administrator" in rows["elevation"]["hint"]
    assert rows["altium"]["status"] == "warn" and rows["dotnet"]["status"] == "fail"
    ok = {row["check"]: row["status"] for row in etch_setup.prerequisites(from_source=True, running=False, admin=True,
                                                                           sdks=["8.0.424"], python=(3, 12))}
    assert set(ok.values()) == {"ok"}


# --------------------------------------------------------------------------- package

def test_package_roundtrip_and_tamper_detection(tmp_path):
    root = _build_tree(tmp_path / "tree")
    out = tmp_path / "dist" / "etch-plugin.zip"
    manifest = etch_setup.package(out, root=root, altium_version="26.10.1.5")
    assert manifest["altium_versions"] == ["26.10.1.5"] and manifest["altium_modules"]["DXP.dll"]
    assert (out.parent / "etch-plugin.zip.sha256").read_text().split()[0] == manifest["zip_sha256"]
    verified, folder = etch_setup.verify_package(out, expected_sha256=manifest["zip_sha256"])
    assert (folder / "bin" / product.PLUGIN_DLL).read_bytes() == product.PLUGIN_DLL.encode()
    assert (folder / product.INSTALL_SCRIPT).is_file() and verified["etch_version"] == manifest["etch_version"]
    with pytest.raises(SetupError, match="sha256"):
        etch_setup.verify_package(out, expected_sha256="0" * 64)
    tampered = tmp_path / "t.zip"
    with zipfile.ZipFile(out) as source, zipfile.ZipFile(tampered, "w") as target:
        for name in source.namelist():
            target.writestr(name, b"evil" if name.endswith(product.PLUGIN_DLL) else source.read(name))
    with pytest.raises(SetupError, match="does not match the manifest"):
        etch_setup.verify_package(tampered, allow_unverified=True)
    with pytest.raises(SetupError, match="no release digest"):
        etch_setup.verify_package(tampered, pin=None)


def test_package_refuses_missing_build_and_unsafe_members(tmp_path):
    with pytest.raises(SetupError, match="missing: ") as error:
        etch_setup.package(tmp_path / "x.zip", root=tmp_path)
    assert "build the plugin first" in error.value.hint
    evil = tmp_path / "evil.zip"
    with zipfile.ZipFile(evil, "w") as archive:
        archive.writestr(etch_setup.MANIFEST_NAME, json.dumps({"schema": product.PACKAGE_SCHEMA, "hrid": product.PLUGIN_HRID,
                                                               "files": {"../x": {"sha256": ""}}}))
        archive.writestr("../x", b"x")
    with pytest.raises(SetupError, match="unsafe"):
        etch_setup.verify_package(evil, allow_unverified=True)


def test_module_compatibility(tmp_path):
    (tmp_path / "DXP.dll").write_bytes(b"a")
    digest = hashlib.sha256(b"a").hexdigest()
    assert etch_setup.module_compatibility({"DXP.dll": digest}, tmp_path) == ("match", [])
    assert etch_setup.module_compatibility({"DXP.dll": "0" * 64}, tmp_path) == ("mismatch", ["DXP.dll"])
    assert etch_setup.module_compatibility({}, tmp_path)[0] == "unknown"


def test_parse_stamp_ignores_noise():
    assert etch_setup.parse_stamp("A.dll " + "AB" * 32 + "\nnoise\n") == {"A.dll": "ab" * 32}


# --------------------------------------------------------------------------- setup flow

def _zip(fake_altium, dxp=b"dxp-26.10.1.5") -> Path:
    root = _build_tree(fake_altium.root / "tree", dxp)
    out = fake_altium.root / "etch-plugin.zip"
    etch_setup.package(out, root=root, altium_version="26.10.1.5")
    return out


def test_setup_dry_run_changes_nothing(fake_altium, monkeypatch):
    calls, lines = [], []
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    result = etch_setup.setup(_args(dry_run=True, altium="26", plugin_zip=str(_zip(fake_altium))), log=lines.append,
                              builds=fake_altium.builds, running=True, admin=False,
                              script_runner=lambda *a: calls.append(a))
    assert result["status"] == "planned" and calls == [] and not (fake_altium.root / "cfg").exists()
    assert result["package"]["compatibility"] == "match"
    assert any(line.startswith("would: register the plugin") for line in lines)
    assert any(line.startswith("runtime user (gets the plugin credentials and the listener): PC\\alice") for line in lines)
    assert any("mcp install" in line for line in lines)


def test_setup_installs_through_the_dev_install_script_and_writes_config(fake_altium, monkeypatch):
    calls = []
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    monkeypatch.setattr(etch_setup, "start_altium", lambda altium: pytest.fail("--no-start started Altium"))
    result = etch_setup.setup(_args(altium="26", plugin_zip=str(_zip(fake_altium))), log=lambda line: None,
                              builds=fake_altium.builds, running=False, admin=True,
                              script_runner=lambda script, arguments: calls.append((script, arguments)) or {"status": "installed"},
                              doctor=lambda: [{"status": "ok", "check": "mode", "detail": "local", "hint": ""}])
    script, arguments = calls[0]
    assert script.name == Path(product.INSTALL_SCRIPT).name
    assert arguments[arguments.index("-AltiumExtensionRoot") + 1].endswith("Extensions")
    assert arguments[arguments.index("-RuntimeUser") + 1] == "PC\\alice" == result["runtime_user"]   # explicit, printed
    config = json.loads((fake_altium.root / "cfg" / "config.json").read_text())
    assert config == {"mode": "local"} and result["doctor"][0]["check"] == "mode"


def test_setup_is_idempotent_when_up_to_date(fake_altium, monkeypatch, tmp_path):
    archive = _zip(fake_altium)
    manifest, _ = etch_setup.verify_package(archive)
    installs = etch_setup.detect_altium(fake_altium.builds)
    release = tmp_path / "release"
    release.mkdir()
    _install_payload(archive, release)                               # the installed release holds this package
    (Path(installs[0].extension_root) / "ExtensionsRegistry.xml").write_text(   # Altium loads that release
        f'<Extensions><Item HRID="{product.PLUGIN_HRID}"><Path>{release}</Path></Item></Extensions>')
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {
        "status": "installed", "dll_sha256": manifest["files"][f"bin/{product.PLUGIN_DLL}"]["sha256"],
        "extension_root": str(release), "registry_path": str(Path(installs[0].extension_root) / "ExtensionsRegistry.xml")})
    calls = []
    etch_setup.setup(_args(altium="26", plugin_zip=str(archive)), log=lambda line: None, builds=fake_altium.builds,
                     running=True, admin=True, script_runner=lambda *a: calls.append(a))
    assert calls == []
    other = etch_setup.detect_altium(fake_altium.builds)[1]          # same DLL, other Altium: not up to date
    assert not etch_setup.receipt_targets({"registry_path": str(Path(installs[0].extension_root) / "x.xml")}, other)


def test_setup_reinstalls_when_only_the_worker_changed(fake_altium, monkeypatch, tmp_path):
    """Same plugin DLL, different worker: the installed release is not this package, so setup installs it
    without --force (a rebuild that changed only the worker once kept the old worker)."""
    archive = _zip(fake_altium)
    manifest, _ = etch_setup.verify_package(archive)
    installs = etch_setup.detect_altium(fake_altium.builds)
    release = tmp_path / "release"
    release.mkdir()
    _install_payload(archive, release)
    (release / product.WORKER_DLL).write_bytes(b"an older worker")
    (Path(installs[0].extension_root) / "ExtensionsRegistry.xml").write_text(
        f'<Extensions><Item HRID="{product.PLUGIN_HRID}"><Path>{release}</Path></Item></Extensions>')
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {
        "status": "installed", "dll_sha256": manifest["files"][f"bin/{product.PLUGIN_DLL}"]["sha256"],
        "extension_root": str(release), "registry_path": str(Path(installs[0].extension_root) / "ExtensionsRegistry.xml")})
    calls, lines = [], []
    result = etch_setup.setup(_args(altium="26", plugin_zip=str(archive)), log=lines.append, builds=fake_altium.builds,
                              running=False, admin=True, script_runner=lambda *a: calls.append(a) or {"status": "installed"},
                              doctor=lambda: [])
    assert len(calls) == 1 and result["payload_differs"] == [product.WORKER_DLL]
    assert not any("already installed" in line for line in lines)
    payload = {name: manifest["files"].get(relative, {}).get("sha256") for name, relative in etch_setup.INSTALLED_PAYLOAD.items()}
    assert etch_setup.installed_payload_differs(release, payload) == [product.WORKER_DLL]
    _install_payload(archive, release)                               # a dialog-policy-only change reinstalls too
    (release / product.DIALOG_POLICY).write_text('{"older": true}')
    assert etch_setup.installed_payload_differs(release, payload) == [product.DIALOG_POLICY]
    _install_payload(archive, release)
    assert etch_setup.installed_payload_differs(release, payload) == []


def _install_payload(archive: Path, release: Path) -> None:
    """What install-plugin.ps1 copies into a release folder (flat), from a package zip."""
    import zipfile
    with zipfile.ZipFile(archive) as package:
        for name, relative in etch_setup.INSTALLED_PAYLOAD.items():
            if relative in package.namelist():
                (release / name).write_bytes(package.read(relative))


def test_setup_refuses_running_altium_and_missing_source(fake_altium, monkeypatch):
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    common = dict(log=lambda line: None, builds=fake_altium.builds, admin=True, script_runner=lambda *a: pytest.fail("ran"))
    with pytest.raises(SetupError) as error:
        etch_setup.setup(_args(altium="26", plugin_zip=str(_zip(fake_altium))), running=True, **common)
    assert error.value.code == "ALTIUM_RUNNING"
    with pytest.raises(SetupError) as error:
        etch_setup.setup(_args(altium="26"), running=False, **common)
    assert error.value.code == "PLUGIN_SOURCE_REQUIRED"


def test_setup_installs_a_release_on_a_later_altium(fake_altium, monkeypatch):
    """The release compiles against the oldest supported Altium; on another Altium the modules differ by design,
    so setup installs it (the plugin probes each action at load) and says so instead of refusing."""
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    lines, calls = [], []
    etch_setup.setup(_args(altium="25", plugin_zip=str(_zip(fake_altium))), log=lines.append, builds=fake_altium.builds,
                     running=False, admin=True, script_runner=lambda script, arguments: calls.append(script.name) or {"status": "installed"},
                     doctor=lambda: [])
    assert Path(product.INSTALL_SCRIPT).name in calls
    assert any("differs from the build's Altium" in line and "etch upgrade check" in line for line in lines)


def test_setup_from_source_dry_run_uses_the_real_build_folder_pick(fake_altium, monkeypatch, tmp_path):
    picked = tmp_path / "net10.0-windows"
    picked.mkdir()
    (picked / product.PLUGIN_DLL).write_bytes(b"newest build")
    asked = []
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    monkeypatch.setattr(etch_setup, "plugin_build_output", lambda root=etch_setup.TOOL_ROOT: asked.append(root) or picked)
    hashed = []
    real_sha = etch_setup._sha256
    monkeypatch.setattr(etch_setup, "_sha256", lambda path: hashed.append(Path(path)) or real_sha(path))
    calls = []
    etch_setup.setup(_args(dry_run=True, altium="26", from_source=True), log=lambda line: None, builds=fake_altium.builds,
                     running=True, admin=False, sdks=["8.0.424"], script_runner=lambda *a: calls.append(a))
    assert calls == [] and asked == [etch_setup.TOOL_ROOT]
    assert picked / product.PLUGIN_DLL in hashed


def test_setup_from_source_builds_against_the_detected_system(fake_altium, monkeypatch):
    calls = []
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    monkeypatch.setattr(etch_setup, "source_root_writers", lambda root, runner=None: [])   # an admin-only tree
    etch_setup.setup(_args(altium="26", from_source=True), log=lambda line: None, builds=fake_altium.builds,
                     running=False, admin=True, sdks=["8.0.424"],
                     script_runner=lambda script, arguments: calls.append((script.name, arguments)) or {})
    assert calls[0][0] == Path(product.BUILD_SCRIPT).name
    assert calls[0][1][calls[0][1].index("-AltiumSystem") + 1].endswith(str(Path("AD26") / "System"))
    assert calls[1][0] == Path(product.INSTALL_SCRIPT).name


def test_setup_from_source_refuses_a_writable_tree_before_building(fake_altium, monkeypatch):
    calls = []
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    monkeypatch.setattr(etch_setup, "source_root_writers", lambda root, runner=None: ["src: S-1-5-11 can change it"])
    with pytest.raises(etch_setup.SetupError) as refused:
        etch_setup.setup(_args(altium="26", from_source=True), log=lambda line: None, builds=fake_altium.builds,
                         running=False, admin=True, sdks=["8.0.424"],
                         script_runner=lambda script, arguments: calls.append(script.name) or {})
    assert refused.value.code == "SOURCE_ROOT_WRITABLE" and calls == []


def test_setup_off_windows_points_to_remote_mode(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    lines = []
    assert etch_setup.setup(_args(), log=lines.append)["status"] == "remote-only"
    assert any("etch setup --connect" in line for line in lines) and not any("ssh" in line.lower() for line in lines)


def test_write_local_config_merges_and_is_idempotent(tmp_path):
    path = tmp_path / "config.json"
    path.write_text(json.dumps({"state_dir": "x"}))
    changed, diff = etch_setup.write_local_config(path)
    assert changed and '+  "mode": "local"' in diff
    assert json.loads(path.read_text()) == {"mode": "local", "state_dir": "x"}
    assert etch_setup.write_local_config(path) == (False, "")
    assert etch_setup.write_local_config(path, instance_id="inst4", dry_run=True)[0]
    assert not (tmp_path / "instances").exists()


def test_uninstall_dry_run_passes_whatif(fake_altium):
    calls = []
    etch_setup.uninstall(_args(dry_run=True, altium="26"), log=lambda line: None, builds=fake_altium.builds,
                         running=True, script_runner=lambda script, arguments: calls.append((script.name, arguments)) or {})
    assert calls[0][0] == "uninstall-managed-plugin.ps1" and calls[0][1][-1] == "-WhatIf"


def test_cli_setup_reports_errors_as_json(monkeypatch, capsys):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    monkeypatch.setattr(etch_setup, "registry_builds", lambda: [])
    monkeypatch.setenv("ProgramFiles", "/nonexistent")
    monkeypatch.delenv("ProgramW6432", raising=False)
    assert etch_cli.main(["setup", "--dry-run"]) == 2
    assert json.loads(capsys.readouterr().err)["error"]["code"] == "ALTIUM_NOT_FOUND"


# --------------------------------------------------------------------------- MCP config

@pytest.mark.parametrize("os_kind", ["windows", "darwin", "linux"])
def test_mcp_entry_and_client_paths_per_os(os_kind, monkeypatch, tmp_path):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: os_kind == "windows")
    monkeypatch.setattr(etch_mcp_config, "_installed", lambda src: False)
    monkeypatch.setattr(sys, "platform", {"windows": "win32", "darwin": "darwin", "linux": "linux"}[os_kind])
    python = tmp_path / "Program Files" / "Python 3.12" / "python.exe"
    env = {"ETCH_INSTANCE": "inst4", "ETCH_TOKEN": "s3cret", "APPDATA": str(tmp_path / "Roaming"),
           "XDG_CONFIG_HOME": str(tmp_path / "xdg")}
    entry = etch_mcp_config.server_entry(env=env, python=str(python), src=tmp_path / "src")
    assert entry["command"] == str(python) and entry["args"] == ["-P", "-m", product.MCP_MODULE]
    assert entry["env"] == {"ETCH_INSTANCE": "inst4", "PYTHONPATH": str(tmp_path / "src")}
    assert "s3cret" not in json.dumps(entry)
    desktop = etch_mcp_config.desktop_config_path(env)
    assert desktop.name == "claude_desktop_config.json"
    assert {"windows": "Roaming", "darwin": "Application Support", "linux": "xdg"}[os_kind] in str(desktop)
    command = etch_mcp_config.claude_code_command(entry)
    if os_kind == "windows":
        assert f'"{python}"' in command                 # spaces quoted for cmd/PowerShell
    else:
        assert f"'{python}'" in command
    assert command.startswith("claude mcp add etch --scope user")


def test_mcp_install_merges_shows_diff_and_needs_consent(tmp_path):
    path = tmp_path / "claude_desktop_config.json"
    path.write_text(json.dumps({"mcpServers": {"other": {"command": "x"}}, "theme": "dark"}))
    entry = {"command": "/py", "args": ["-I", "-m", product.MCP_MODULE]}
    lines = []
    refused = etch_mcp_config.install("claude-desktop", entry, path=path, yes=False, confirm=lambda prompt: False, log=lines.append)
    assert not refused["changed"] and "after" in refused["change"] and json.loads(path.read_text())["mcpServers"].keys() == {"other"}
    done = etch_mcp_config.install("claude-desktop", entry, path=path, yes=True, confirm=None, log=lines.append)
    data = json.loads(path.read_text())
    assert done["changed"] and data["theme"] == "dark" and set(data["mcpServers"]) == {"other", "etch"}
    assert (tmp_path / "claude_desktop_config.json.etch-backup").is_file()
    assert not etch_mcp_config.install("claude-desktop", entry, path=path, yes=True, confirm=None, log=lines.append)["changed"]


def test_cli_mcp_config_json(capsys, monkeypatch):
    monkeypatch.delenv("ETCH_INSTANCE", raising=False)
    assert etch_cli.main(["mcp", "config", "--json"]) == 0
    entry = json.loads(capsys.readouterr().out)["entry"]
    assert entry["command"] == os.path.abspath(sys.executable) and entry["args"][1:] == ["-m", product.MCP_MODULE]
    assert entry["args"][0] in ("-I", "-P")


def test_cli_mcp_install_project_scope(tmp_path, capsys):
    assert etch_cli.main(["mcp", "install", "--client", "claude-code", "--project", str(tmp_path), "--yes"]) == 0
    assert "etch" in json.loads((tmp_path / ".mcp.json").read_text())["mcpServers"]


def test_dry_run_package_check_writes_nothing(fake_altium, monkeypatch, tmp_path):
    archive = _zip(fake_altium)
    made = []
    monkeypatch.setattr(etch_setup.tempfile, "mkdtemp", lambda **kw: made.append(kw) or str(tmp_path / "x"))
    manifest, folder = etch_setup.verify_package(archive, extract=False)
    assert folder is None and made == [] and manifest["hrid"] == product.PLUGIN_HRID


def test_setup_skip_plugin_only_configures(fake_altium, monkeypatch):
    server = fake_altium.root / "PD" / "Etch" / "Plugin" / "server.json"
    server.parent.mkdir(parents=True)
    server.write_text(json.dumps({"prefixes": ["http://127.0.0.1:8766/"], "bearerToken": "t" * 40}))
    result = etch_setup.setup(_args(skip_plugin=True), log=lambda line: None, builds=fake_altium.builds[1:],
                              script_runner=lambda *a: pytest.fail("installed"), doctor=lambda: [])
    assert result["status"] == "configured" and result["listener"] == "http://127.0.0.1:8766"
    assert json.loads((fake_altium.root / "cfg" / "config.json").read_text()) == {"mode": "local"}
    server.unlink()
    with pytest.raises(SetupError) as error:
        etch_setup.setup(_args(skip_plugin=True), log=lambda line: None, builds=fake_altium.builds[1:])
    assert error.value.code == "PLUGIN_NOT_INSTALLED"



def test_mcp_install_prints_only_our_entry_redacted_and_keeps_modes(tmp_path):
    path = tmp_path / "claude_desktop_config.json"
    path.write_text(json.dumps({"mcpServers": {"other": {"command": "x", "env": {"OTHER_API_KEY": "sk-secret"}},
                                               "etch": {"command": "old", "env": {"ETCH_INSTANCE": "inst4"}}}}))
    os.chmod(path, 0o640)
    lines = []
    etch_mcp_config.install("claude-desktop", {"command": "/py", "args": [], "env": {"PYTHONPATH": "/src"}},
                            path=path, yes=True, confirm=None, log=lines.append)
    printed = "\n".join(lines)
    assert "sk-secret" not in printed and "OTHER_API_KEY" not in printed and "inst4" not in printed and "/src" not in printed
    assert "<redacted>" in printed and '"old"' in printed and '"/py"' in printed
    if os.name != "nt":
        assert stat.S_IMODE(path.stat().st_mode) == 0o640
        assert stat.S_IMODE((tmp_path / "claude_desktop_config.json.etch-backup").stat().st_mode) == 0o600


def test_altium_version_matches_dotted_components(tmp_path):
    def install(version):
        return etch_setup.AltiumInstall(version, str(tmp_path / version), "", "", None)
    installs = [install("24.10.1.3"), install("24.1.2.7"), install("24.1.5.1")]
    assert etch_setup.choose_altium(installs, "24.10").version == "24.10.1.3"
    assert etch_setup.choose_altium(installs, "24.1.2").version == "24.1.2.7"
    with pytest.raises(SetupError) as error:
        etch_setup.choose_altium(installs, "24.1")           # 24.1.2 and 24.1.5, never 24.10
    assert error.value.code == "ALTIUM_AMBIGUOUS" and "24.1.5.1" in error.value.hint and "24.10" in error.value.hint


def test_setup_refuses_unstamped_package_and_cleans_failed_unpack(fake_altium, monkeypatch, tmp_path):
    root = _build_tree(fake_altium.root / "tree")
    (root / product.PLUGIN_STAMP_OUTPUT).unlink()
    archive = fake_altium.root / "nostamp.zip"
    etch_setup.package(archive, root=root)
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    with pytest.raises(SetupError) as error:
        etch_setup.setup(_args(altium="26", plugin_zip=str(archive), sha256=hashlib.sha256(archive.read_bytes()).hexdigest()), log=lambda line: None, builds=fake_altium.builds,
                         running=False, admin=True, script_runner=lambda *a: pytest.fail("ran"))
    assert error.value.code == "PACKAGE_ALTIUM_UNKNOWN"
    folder = tmp_path / "unpack"
    monkeypatch.setattr(etch_setup.tempfile, "mkdtemp", lambda **kw: str(folder.mkdir() or folder))
    with zipfile.ZipFile(archive, "a") as handle:
        handle.writestr("stray.bin", b"x")                   # not in the manifest: refused after unpack began
    with pytest.raises(SetupError):
        etch_setup.verify_package(archive, allow_unverified=True)
    assert not folder.exists()


def test_altium_minimum_supported_is_26_12():
    assert product.ALTIUM_MINIMUM_SUPPORTED == "26.12"
    assert [product.altium_supported(v) for v in ("26.12.2.9", "26.12", "27.1.0.4", "26.10.1.5", "25.8.1.20", "", None, "x")] \
        == [True, True, True, False, False, False, False, False]


def test_setup_refuses_an_altium_older_than_26_12(fake_altium, monkeypatch):
    monkeypatch.setattr(product, "ALTIUM_MINIMUM_SUPPORTED", "26.12")
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    with pytest.raises(SetupError) as error:
        etch_setup.setup(_args(altium="26", plugin_zip=str(_zip(fake_altium))), log=lambda line: None,
                         builds=fake_altium.builds, running=False, admin=True, script_runner=lambda *a: pytest.fail("ran"))
    assert error.value.code == "ALTIUM_UNSUPPORTED" and "26.12 or newer" in str(error.value)
