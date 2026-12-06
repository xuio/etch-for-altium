"""S7: the Windows installer (windows/installer/etch-for-altium.iss, scripts/build-installer.ps1, the installer workflow).

Static checks; the installer itself is compiled and run on a Windows machine.
"""
import base64
import hashlib
import json
import os
import re
import shlex
import sys
import zipfile
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_mcp_catalog, etch_setup
from etch_for_altium.etch_setup import SetupError

ROOT = Path(__file__).resolve().parents[1]
ISS = ROOT / "windows" / "installer" / "etch-for-altium.iss"
BUILD = ROOT / "scripts" / "build-installer.ps1"
WORKFLOW = ROOT / ".github" / "workflows" / "installer.yml"
INSTALLER_MODES = ("full", "restricted", "read-only")
sys.path.insert(0, str(ROOT / "scripts"))
import check_installer_inputs as inputs  # noqa: E402


# --------------------------------------------------------------------------- .iss parsing

def _text() -> str:
    return ISS.read_text(encoding="utf-8")


def _defines() -> dict[str, str]:
    """ISPP #define values ("..." or '...' literals and names joined with +)."""
    values: dict[str, str] = {"AppVersion": "9.9.9"}
    for name, expr in re.findall(r"(?m)^#define (\w+) (.+)$", _text()):
        out = ""
        for token in re.findall(r"\"[^\"]*\"|'[^']*'|\w+", expr):
            out += token[1:-1] if token[0] in "\"'" else values[token]
        values[name] = out
    return values


def _expand(text: str) -> str:
    defines = _defines()
    return re.sub(r"\{#(\w+)\}", lambda match: defines[match.group(1)], text)


def _section(name: str) -> list[str]:
    match = re.search(rf"(?ms)^\[{name}\]\n(.*?)(?=^\[|\Z)", _text())
    assert match, name
    return [line for line in match.group(1).splitlines() if line.strip() and not line.startswith(";")]


def _entry(line: str) -> dict[str, str]:
    """One Inno entry line (Key: value; Key: "quoted") -> dict. Inside quotes, a doubled quote is one quote."""
    fields = {}
    for key, quoted, bare in re.findall(r'(\w+):\s*(?:"((?:[^"]|"")*)"|([^;]*))(?:;|$)', line):
        fields[key] = quoted.replace('""', '"') if quoted else bare.strip()
    return fields


def _etch_args(params: str) -> list[str]:
    """The etch argv a [Run]/[Code] command line hands to the bundled Python (after `-I -m etch_for_altium.etch_cli`)."""
    params = params.replace("%USERPROFILE%", "C:/profile/someone").replace("%APPDATA%", "C:/profile/someone/AppData")
    if params.startswith('/d /c "'):                  # cmd /c then strips the first and the last quote
        assert params.endswith('"'), params
        params = "/d /c " + params[len('/d /c "'):-1]
    marker = "-I -m etch_for_altium.etch_cli "
    assert marker in params, params
    tail = params.split(marker, 1)[1]
    return shlex.split(tail.replace("\\", "/"))


def _parses(argv: list[str]) -> object:
    return etch_cli.build_parser().parse_args(argv)


def test_setup_section_is_per_machine_admin_into_program_files() -> None:
    setup = {key: value for key, _, value in (line.partition("=") for line in _section("Setup"))}
    assert setup["PrivilegesRequired"] == "admin"
    assert setup["DefaultDirName"] == r"{commonpf64}\etch"
    assert setup["DisableDirPage"] == "yes" and setup["UsePreviousAppDir"] == "no"
    assert "PrivilegesRequiredOverridesAllowed" not in setup           # never a per-user install
    assert setup["OutputBaseFilename"] == "etch-for-altium-setup-{#AppVersion}"
    # /DIR= cannot move the elevated code out of Program Files.
    assert "CompareText(RemoveBackslashUnlessRoot(WizardDirValue), ExpandConstant('{commonpf64}\\etch'))" in _text()


def test_bundled_python_always_runs_isolated() -> None:
    assert _defines()["EtchCli"] == "-I -m etch_for_altium.etch_cli"
    for name in ("etch.cmd", "etch-mcp.cmd"):
        launcher = (ISS.parent / name).read_text()
        assert '"%~dp0..\\python\\python.exe" -I -m etch_for_altium.' in launcher
    code = _text().split("[Code]", 1)[1]
    assert all(" -m etch_for_altium" not in line or "{#EtchCli}" in line for line in code.splitlines()
               if "Params :=" in line)


def test_plugin_zip_is_the_last_file_and_triggers_setup() -> None:
    files = [_entry(line) for line in _section("Files")]
    assert files[-1]["Source"] == r"{#PayloadDir}\plugin\{#PluginZip}"
    assert files[-1]["AfterInstall"] == "ConfigureEtch"
    assert all("AfterInstall" not in entry for entry in files[:-1])


def test_setup_step_keeps_every_protection() -> None:
    defines = _defines()
    argv = shlex.split(defines["SetupArgs"]) + ["C:/Program Files/etch/plugin/etch-plugin-9.9.9.zip"]
    args = _parses(argv)
    assert args.command == "setup" and args.no_start and args.plugin_zip.endswith("etch-plugin-9.9.9.zip")
    assert not (args.sha256 or args.allow_unverified or args.from_source or args.allow_writable_source or args.force)
    for banned in ("--allow-unverified", "--sha256", "--allow-writable-source", "--from-source", "--force",
                   "--skip-plugin", "--allow-remote"):
        assert banned not in _text()
    code = _text().split("[Code]", 1)[1]
    # Elevated, from Program Files, the zip from Program Files; a failure rolls setup back.
    assert "Params := '{#EtchCli} {#SetupArgs} \"' + ExpandConstant('{app}\\plugin\\{#PluginZip}') + '\"';" in code
    assert "RaiseException('etch setup failed" in code
    # The runtime user: etch setup's own choice, or an explicit /RUNTIMEUSER= (validated, quoted).
    assert "' --runtime-user \"' + RuntimeUserParam() + '\"'" in code


def test_run_lines_per_option_run_as_the_original_user() -> None:
    runs = [_entry(_expand(line)) for line in _section("Run")]
    by_check: dict[str, list[dict]] = {}
    for entry in runs:
        flags = entry["Flags"].split()
        assert {"runasoriginaluser", "runhidden", "waituntilterminated"} <= set(flags)
        assert "postinstall" not in flags and "shellexec" not in flags
        assert entry["Filename"] == "{cmd}" and entry["Parameters"].startswith("/d /c ")
        by_check.setdefault(entry["Check"], []).append(entry)
    # `update auto on` runs from [Code] (TurnOnAutoUpdate), so a failure is logged and shown on the finish page.
    assert sorted(by_check) == ["NoAutoUpdate", "WantMcp", "WantSkills"]
    assert [_etch_args(entry["Parameters"]) for entry in by_check["NoAutoUpdate"]] == [["update", "auto", "off"]]

    mcp = [_etch_args(entry["Parameters"]) for entry in by_check["WantMcp"]]
    assert [argv[:4] for argv in mcp] == [["mcp", "install", "--client", "claude-desktop"],
                                          ["mcp", "install", "--client", "claude-code"]]
    for argv in mcp:
        args = _parses(argv)
        assert args.yes and args.no_skills and args.root == ["C:/Etch"] and not args.restricted
    code_args = _parses(mcp[1])
    assert code_args.path == "C:/profile/someone/.claude.json"
    # Each client only when it is on this PC (its folder or config exists).
    assert 'if exist "%APPDATA%\\Claude"' in by_check["WantMcp"][0]["Parameters"]
    assert 'if exist "%USERPROFILE%\\.claude.json"' in by_check["WantMcp"][1]["Parameters"]

    (skills,) = by_check["WantSkills"]
    expanded = skills["Parameters"]
    # cmd /c strips one pair of outer quotes when the line starts with a quote: the line carries that extra pair.
    assert expanded.startswith('/d /c ""{app}\\python\\python.exe" ') and expanded.endswith('skills""')
    args = _parses(_etch_args(expanded))
    assert args.command == "skills" and args.dir == "C:/profile/someone/.claude/skills"


def test_access_step_per_mode() -> None:
    code = _text().split("[Code]", 1)[1]
    assert "Params := '{#EtchCli} {#AccessArgs} ' + AccessMode();" in code
    assert "ExecAsOriginalUser(PythonExe(), Params" in code                 # the user's config, not the admin's
    assert "RaiseException('Could not set the MCP agent access mode" in code  # fail closed, before etch setup runs
    for mode in INSTALLER_MODES:
        assert f"Result := '{mode}'" in code                                  # AccessMode() can return it
        assert f"(etch mcp access {mode})" in code                            # the help line names the CLI command
        argv = shlex.split(_defines()["AccessArgs"]) + [mode]
        if mode in etch_mcp_catalog.ACCESS_MODES:
            assert _parses(argv).mode == mode
    # Full is preselected unless /ACCESS= or the previous install says otherwise; an unknown /ACCESS= stops setup.
    assert "GetPreviousData('AgentAccess', 'full')" in code and "else FullRadio.Checked := True" in code
    assert "/ACCESS= must be full, restricted or read-only." in code
    assert "Result := (Mode = 'full') or (Mode = 'restricted') or (Mode = 'read-only');" in code
    # The radio captions are the brief's wording.
    assert "'Full: let AI agents run every etch action, including approvals and releases'" in code
    assert "'Restricted: a person approves and releases'" in code
    assert "'Read-only: agents can only read, inspect, check and render'" in code
    assert "not against a prompt-injected agent" in code


def test_installer_modes_match_the_cli() -> None:
    assert set(etch_mcp_catalog.ACCESS_MODES) <= set(INSTALLER_MODES)
    if "read-only" in etch_mcp_catalog.ACCESS_MODES:                          # once lane R5 is merged
        assert tuple(etch_mcp_catalog.ACCESS_MODES) == INSTALLER_MODES


def test_uninstall_runs_etch_uninstall_and_keeps_settings_by_default() -> None:
    defines = _defines()
    args = _parses(shlex.split(defines["UninstallArgs"]))
    assert args.command == "uninstall" and args.remove_releases and not args.remove_settings
    args = _parses(shlex.split(defines["UninstallArgs"]) + [defines["RemoveSettingsArg"]])
    assert args.remove_settings
    code = _text().split("[Code]", 1)[1]
    assert "RemoveSettings := ExpandConstant('{param:REMOVESETTINGS|0}') = '1';" in code
    assert "MB_YESNO or MB_DEFBUTTON2) = IDYES;" in code                     # "No" (keep) is the default button
    assert "if RemoveSettings then Params := Params + ' {#RemoveSettingsArg}';" in code


def test_no_network_at_install_time() -> None:
    text = _text()
    for banned in ("DownloadTemporaryFile", "CreateDownloadPage", "Invoke-WebRequest", "curl ", "pip install"):
        assert banned not in text
    urls = re.findall(r"https?://\S+", text)
    assert all(url.startswith("https://github.com/xuio/etch-for-altium") for url in urls)


# --------------------------------------------------------------------------- input checks

def _bundle_line(digest: str) -> str:
    statement = {"_type": "https://in-toto.io/Statement/v1", "subject": [{"name": "x", "digest": {"sha256": digest}}],
                 "predicateType": "https://slsa.dev/provenance/v1"}
    payload = base64.b64encode(json.dumps(statement).encode()).decode()
    return json.dumps({"mediaType": "application/vnd.dev.sigstore.bundle.v0.3+json",
                       "dsseEnvelope": {"payload": payload, "payloadType": "application/vnd.in-toto+json"}})


def _inputs(tmp_path: Path, *, version: str = "1.2.3", pin: dict | None | bool = True, sidecars: bool = True):
    tmp_path.mkdir(parents=True, exist_ok=True)
    plugin = tmp_path / f"etch-plugin-{version}.zip"
    plugin.write_bytes(b"plugin bytes")
    digest = hashlib.sha256(plugin.read_bytes()).hexdigest()
    wheel = tmp_path / f"etch_for_altium-{version}-py3-none-any.whl"
    with zipfile.ZipFile(wheel, "w") as archive:
        archive.writestr("etch_for_altium/__init__.py", "")
        archive.writestr(f"etch_for_altium-{version}.dist-info/METADATA",   # dependencies must be hash-pinned
                         "Metadata-Version: 2.1\nName: etch-for-altium\nRequires-Dist: Pillow>=10\nRequires-Dist: resvg-py<0.6,>=0.5\n")
        if pin is True:
            pin = {"sha256": digest, "etch_version": version}
        if pin:
            archive.writestr(inputs.PIN_MEMBER, json.dumps(pin))
    if sidecars:
        for path in (wheel, plugin):
            inputs.sidecar_for(path).write_text(_bundle_line(hashlib.sha256(path.read_bytes()).hexdigest()) + "\n")
    return wheel, plugin, digest


def _refused(code: str, *argv) -> None:
    with pytest.raises(inputs.Refused) as caught:
        inputs.check(*argv)
    assert caught.value.code == code


def test_inputs_pass_with_pin_and_both_sidecars(tmp_path: Path) -> None:
    wheel, plugin, digest = _inputs(tmp_path)
    result = inputs.check("1.2.3", wheel, plugin)
    assert result["plugin_zip"]["sha256"] == digest and result["plugin_zip"]["pinned_by_wheel"]
    assert inputs.main(["--version", "1.2.3", "--wheel", str(wheel), "--plugin-zip", str(plugin)]) == 0


def test_inputs_refuse_a_wheel_without_the_embedded_digest(tmp_path: Path) -> None:
    wheel, plugin, _ = _inputs(tmp_path, pin=None)
    _refused("DIGEST_MISSING", "1.2.3", wheel, plugin)


def test_inputs_refuse_a_digest_or_version_mismatch(tmp_path: Path) -> None:
    wheel, plugin, _ = _inputs(tmp_path, pin={"sha256": "0" * 64, "etch_version": "1.2.3"})
    _refused("DIGEST_MISMATCH", "1.2.3", wheel, plugin)
    wheel, plugin, digest = _inputs(tmp_path / "v", pin=None)
    with zipfile.ZipFile(wheel, "a") as archive:
        archive.writestr(inputs.PIN_MEMBER, json.dumps({"sha256": digest, "etch_version": "1.2.2"}))
    _refused("DIGEST_MISMATCH", "1.2.3", wheel, plugin)


def test_inputs_refuse_a_plugin_zip_without_its_attestation_sidecar(tmp_path: Path) -> None:
    wheel, plugin, _ = _inputs(tmp_path)
    inputs.sidecar_for(plugin).unlink()
    _refused("ATTESTATION_MISSING", "1.2.3", wheel, plugin)
    inputs.sidecar_for(plugin).write_text("")
    _refused("ATTESTATION_MISSING", "1.2.3", wheel, plugin)


def test_inputs_refuse_a_sidecar_for_other_bytes_or_garbage(tmp_path: Path) -> None:
    wheel, plugin, _ = _inputs(tmp_path)
    inputs.sidecar_for(plugin).write_text(_bundle_line("1" * 64) + "\n")
    _refused("ATTESTATION_MISMATCH", "1.2.3", wheel, plugin)
    inputs.sidecar_for(plugin).write_text("not json\n")
    _refused("ATTESTATION_INVALID", "1.2.3", wheel, plugin)
    wheel, plugin, _ = _inputs(tmp_path / "w")
    inputs.sidecar_for(wheel).unlink()
    _refused("ATTESTATION_MISSING", "1.2.3", wheel, plugin)


def test_inputs_refuse_wrong_names_and_versions(tmp_path: Path) -> None:
    wheel, plugin, _ = _inputs(tmp_path)
    _refused("NAME_MISMATCH", "1.2.4", wheel, plugin)
    _refused("VERSION_INVALID", "1.2", wheel, plugin)


def test_build_script_order_and_no_override() -> None:
    script = BUILD.read_text(encoding="utf-8")
    order = ["New-EtchPrivateFolder $work", "check_installer_inputs.py') --version", "gh attestation verify $file --bundle",
             "-I -m pip install", "changed after verification", "& $Iscc /Q"]
    positions = [script.index(marker) for marker in order]
    assert positions == sorted(positions)
    assert "attestation.jsonl" in script and "Missing input" in script
    assert not re.search(r"(?i)\[switch\]\$(Allow|Skip|Force)", script)        # no way around the checks
    assert "--only-binary=:all:" in script and "-I -m pip install" in script
    assert "$checked.plugin_zip.sha256" in script                              # the bundled etch pins the same zip


def test_workflow_builds_from_attested_release_assets() -> None:
    workflow = WORKFLOW.read_text(encoding="utf-8")
    assert "runs-on: windows-latest" in workflow and "workflow_dispatch" in workflow
    for uses in re.findall(r"uses:\s*(\S+)", workflow):
        assert re.fullmatch(r"[\w.-]+/[\w.-]+@[0-9a-f]{40}", uses), uses
    assert "gh attestation download" in workflow and ".attestation.jsonl" in workflow
    assert "./scripts/build-installer.ps1" in workflow
    assert "subject-path: |\n            dist/etch-for-altium-setup-*.exe\n" in workflow
    assert "persist-credentials: false" in workflow


# --------------------------------------------------------------------------- docs

def test_docs_name_the_three_modes_like_the_cli() -> None:
    readme = (ROOT / "README.md").read_text(encoding="utf-8")
    section = readme.split("### Windows installer", 1)[1].split("\n## ", 1)[0]
    for mode in INSTALLER_MODES:
        assert f"etch mcp access {mode}" in section
    assert "etch-for-altium-setup-" in section and "unsigned" in section.lower()


# --------------------------------------------------------------------------- etch uninstall --remove-settings

def _settings_env(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> dict[str, str]:
    monkeypatch.setenv("HOME", str(tmp_path / "home"))
    monkeypatch.setattr(Path, "home", classmethod(lambda cls: tmp_path / "home"))
    env = {"PROGRAMDATA": str(tmp_path / "pd"), "APPDATA": str(tmp_path / "appdata")}
    for folder in etch_setup.settings_folders(env):
        folder.mkdir(parents=True)
        (folder / "config.json").write_text("{}")
    return env


def test_remove_settings_deletes_plugin_and_user_config(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    env = _settings_env(tmp_path, monkeypatch)
    folders = etch_setup.settings_folders(env)
    assert folders[0] == tmp_path / "pd" / "Etch" / "Plugin"
    assert etch_setup.remove_settings(env=env, dry_run=True, log=lambda line: None) == [str(f) for f in folders]
    assert all(folder.exists() for folder in folders)
    etch_setup.remove_settings(env=env, log=lambda line: None)
    assert not any(folder.exists() for folder in folders)
    assert (tmp_path / "pd" / "Etch").is_dir()                                # only the Plugin settings go


def test_remove_settings_never_touches_an_etch_config_folder(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    env = _settings_env(tmp_path, monkeypatch)
    custom = tmp_path / "projects" / "etch.json"
    custom.parent.mkdir()
    custom.write_text("{}")
    env["ETCH_CONFIG"] = str(custom)
    assert etch_setup.settings_folders(env) == [tmp_path / "pd" / "Etch" / "Plugin"]
    etch_setup.remove_settings(env=env, log=lambda line: None)
    assert custom.is_file()


def test_remove_settings_refuses_a_link(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    env = _settings_env(tmp_path, monkeypatch)
    plugin = etch_setup.settings_folders(env)[0]
    target = tmp_path / "elsewhere"
    target.mkdir()
    (target / "keep.txt").write_text("keep")
    for child in plugin.iterdir():
        child.unlink()
    plugin.rmdir()
    os.symlink(target, plugin)
    with pytest.raises(SetupError) as caught:
        etch_setup.remove_settings(env=env, log=lambda line: None)
    assert caught.value.code == "SETTINGS_LINK"
    assert (target / "keep.txt").is_file() and etch_setup.settings_folders(env)[1].is_dir()


def test_install_doc_names_the_installer_switches() -> None:
    distribution = (ROOT / "docs" / "INSTALL.md").read_text(encoding="utf-8")
    assert "/ACCESS=" in distribution and "/REMOVESETTINGS=1" in distribution
    for mode in INSTALLER_MODES:
        assert mode in distribution.split("## Windows installer", 1)[1].split("\n## ", 1)[0]


def test_export_manifest_ships_the_installer() -> None:
    from monorepo_files import require  # export-manifest.json itself is not exported
    manifest = json.loads(require(ROOT / "export-manifest.json").read_text(encoding="utf-8"))
    assert "windows/installer/**" in manifest["include"]


def test_offline_bundle_installs_etch_itself() -> None:
    """The offline workstation bundle pip-installed only pytest and Pillow: etch never got installed, resvg-py was missing."""
    package = (ROOT / "windows" / "package-offline-workstation.ps1").read_text(encoding="utf-8")
    assert "python_packages=@('etch-for-altium')" in package
    for pattern in ("etch_for_altium-*.whl", "pillow-*.whl", "resvg_py-*.whl"):
        assert pattern in package
    install = (ROOT / "windows" / "install-offline-workstation.ps1").read_text(encoding="utf-8")
    assert "--no-index --find-links (Join-Path $stage 'wheels') @($manifest.python_packages)" in install
