"""Elevated writes never follow links, config-tree owner checks, native design-file backstop, C# leftovers,
installer upgrade safety / hash-pinned dependencies / two-account elevation, --no-start, and follow-ups from the first install test.

There is no pwsh or ISCC on the build Mac: the PowerShell and Inno parts are checked statically (as R4 and S7 did).
Every test here fails on the code before the fix.
"""
from __future__ import annotations

import re
import shutil
import types
import zipfile
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_setup
from etch_for_altium.etch_setup import SetupError
from test_etch_setup import _args, _zip, fake_altium, windows  # noqa: F401  (pytest fixtures)

ROOT = Path(__file__).parents[1]
WINDOWS = ROOT / "windows"
NATIVE = ROOT / "native" / "managed-plugin" / "src"
ISS = (WINDOWS / "installer" / "etch-for-altium.iss").read_text()
ELEVATED_WRITERS = ["etch-dev-install-host", "etch-dev-reload", "run-managed-plugin-install", "install-plugin",
                    "deploy-managed-worker", "invoke-managed-action", "start-managed-altium", "etch-m0-restart-altium",
                    "install-offline-workstation", "new-managed-api-certificate", "configure-managed-http-listener",
                    "set-server-json-keys"]
# The export leaves out the internal lab script (export-manifest.json), so a standalone checkout lacks it.
DEV_ONLY_WRITERS = {"etch-m0-restart-altium"}
ELEVATED_WRITERS = [n for n in ELEVATED_WRITERS if n not in DEV_ONLY_WRITERS or (WINDOWS / f"{n}.ps1").is_file()]


def _ps(name: str) -> str:
    return (WINDOWS / f"{name}.ps1").read_text()


def _block(text: str) -> str:
    start, end = text.index("# >>> etch-nofollow"), text.index("# <<< etch-nofollow")
    return text[start:end]


# --------------------------------------------------------------------------- task 1: elevated writes (finding 3)

def test_every_elevated_writer_carries_the_same_nofollow_block():
    blocks = {name: _block(_ps(name)) for name in ELEVATED_WRITERS}
    reference = blocks["install-plugin"]
    assert all(block == reference for block in blocks.values())
    assert "[IO.FileMode]::CreateNew" in reference and "[IO.FileAttributes]::ReparsePoint" in reference
    assert "GetDirectoryName($p)" in reference              # every ancestor up to the drive root
    assert "Assert-EtchNoLink $full" in reference.split("function Write-EtchFileNoFollow")[1]   # re-checked after


def test_markers_are_never_created_through_new_item_force():
    # Old code: New-Item -ItemType File -Force (follows a file link and truncates its target) under C:\Etch.
    for name in [n for n in ("etch-dev-install-host", "run-managed-plugin-install", "start-managed-altium",
                             "etch-m0-restart-altium") if n in ELEVATED_WRITERS]:
        text = _ps(name)
        assert "New-Item -ItemType File" not in text, name
        assert re.search(r"Write-EtchFileNoFollow '?\$?[^\n]*planned-stop[^\n]*-KeepExisting", text) or \
            "Write-EtchFileNoFollow $marker ([byte[]]@()) -KeepExisting" in text, name


def test_elevated_outputs_default_to_the_admin_only_root():
    host, reload_, run = _ps("etch-dev-install-host"), _ps("etch-dev-reload"), _ps("run-managed-plugin-install")
    assert "[string]$WorkRoot = 'C:\\Etch\\incoming\\etch-dev'" not in host + reload_
    assert "'Etch\\receipts')" in host and "'etch-dev'" in host
    assert "if ($elevated) { Join-Path (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch\\receipts')" in reload_
    assert "[string]$ResultPath='C:\\Etch\\evidence" not in run and "'managed-plugin-install-run.json'" in run
    assert "Set-Content -LiteralPath $ResultPath" not in run
    offline = _ps("install-offline-workstation")
    assert "[string]$EvidenceRoot='C:\\ProgramData\\Etch\\receipts\\offline-install'" in offline


def test_receipts_and_plugin_tree_writes_do_not_follow_links():
    install = _ps("install-plugin")
    assert "Set-Content -LiteralPath $ReceiptPath" not in install
    assert "Write-EtchTextNoFollow $ReceiptPath" in install
    assert "Copy-Item -LiteralPath $workerSource -Destination (Join-Path $workerCurrent" not in install
    assert "Copy-EtchFileNoFollow $workerSource (Join-Path $workerCurrent 'Etch.Worker.dll')" in install
    worker = _ps("deploy-managed-worker")
    assert "Copy-Item -LiteralPath $temporary -Destination $destination -Force" not in worker
    assert "Write-EtchFileNoFollow $destination $bytes" in worker
    keys = _ps("set-server-json-keys")
    assert '$temporary = "$file.etch-new"' not in keys                     # a fixed, plantable temporary name
    assert "New-EtchFileNoFollow $temporary" in keys and "Assert-EtchNoLink $file" in keys
    listener = _ps("configure-managed-http-listener")
    assert "New-EtchFileNoFollow $temporary" in listener and "Assert-EtchNoLink $Path" in listener
    cert = _ps("new-managed-api-certificate")
    assert "Export-Certificate" not in cert and "Write-EtchFileNoFollow $PublicCertificatePath" in cert
    assert "Write-EtchTextNoFollow $Path $Text" in _ps("invoke-managed-action")


def test_dev_client_no_longer_points_the_elevated_scripts_at_c_etch():
    ops = (ROOT / "src" / "etch_for_altium" / "etch_ops.py").read_text()
    assert "-WorkRoot {incoming}" not in ops and '"-WorkRoot", str(folder)' not in ops


# --------------------------------------------------------------------------- task 2: Protect-EtchConfigAcl (finding 4)

def _function(text: str, name: str) -> str:
    start = text.index(f"function {name}(")
    return text[start:text.index("\nfunction ", start + 1)]


def test_config_acl_checks_owners_and_locks_the_root_before_recursion():
    body = _function(_ps("install-plugin"), "Protect-EtchConfigAcl")
    assert body.index("Assert-EtchConfigOwners $Root $allowed") < body.index("$commands=")
    first = body[body.index("$commands=@(,@("):].split("\n", 1)[0]
    assert "'/T'" not in first                                              # old: /setowner /T /L on the root first
    assert body.count("Assert-EtchConfigOwners $Root $allowed") == 2        # before any change and after the lock
    owners = _function(_ps("install-plugin"), "Assert-EtchConfigOwners")
    assert "Get-EtchTreeEntries $Root" in owners and "GetOwner" in owners


def test_protect_config_only_runs_the_admin_root_check_first():
    text = _ps("install-plugin")
    block = text[text.index("if($ProtectConfigOnly){"):text.index("if($ProtectRootsOnly){")]
    assert block.index("admin_root=(Protect-EtchTree") < block.index("config=(Protect-EtchConfigAcl")


def test_protected_roots_are_scanned_for_links_on_every_run():
    # Install test finding: the walk ran only while the root was not yet right, so a junction under a locked admin root
    # passed. The admin root (RX) is still walked on every run; the data root (M) only when recursive icacls follow
    # (INSTSCAN1, test below).
    body = _function(_ps("install-plugin"), "Protect-EtchTree")
    assert "$plan.tree_scan=[bool]($plan.exists -and ($UserRights -eq 'RX' -or -not $done))" in body
    assert "if($plan.tree_scan){Assert-EtchTreeOwners $Root (Get-EtchTreeEntries $Root)" in body
    assert "(-not $done -or $Writable.Count -gt 0)){Assert-EtchTreeOwners" not in body


def test_an_already_right_data_root_is_never_enumerated():
    # INSTSCAN1: every install walked all of C:\Etch (instances\ > 849k entries: 35 min, 9.6 GB) although the data
    # root was already right and nothing recursive followed. Each whole-root walk must be gated: by tree_scan (false for
    # a right M root) or by RX; per-child walks only inside the not-yet-right branch. Never a -Recurse listing.
    text = _ps("install-plugin")
    body = _function(text, "Protect-EtchTree")
    assert "-Recurse" not in body and "-Recurse" not in _function(text, "Get-EtchTreeEntries")
    done = body.index("$done=")
    repair = body.index("if(-not $done -and $plan.exists){")
    for line in body.splitlines():
        if "Get-EtchTreeEntries $Root" in line:
            assert "if($plan.tree_scan){" in line or "if($UserRights -eq 'RX'){" in line, line
    assert body.index("$plan.tree_scan=") > done
    # Per-child walks (icacls /T follows links) stay, but only in the repair branch, never for a right root.
    for at in [i for i in range(len(body)) if body.startswith("Get-EtchTreeEntries $child.FullName", i)]:
        assert at > repair
    # The data root has no -Writable child, so a right data root runs no recursive icacls at all.
    assert "Protect-EtchTree -Root $DataRoot -RuntimeUser $RuntimeUser -UserRights M\n" in text


# --------------------------------------------------------------------------- task 3: native design-file backstop (finding 6)

def test_native_writers_refuse_design_files():
    core = (NATIVE / "Etch.ProviderData" / "OutputFolderCore.cs").read_text()
    keys = re.search(r"DesignGuardedOutputKeys = \[([^\]]*)\]", core).group(1)
    for key in ("bundle_path", "review_path", "netlist_path"):
        assert f'"{key}"' in keys
    expectations = {
        "Etch.Plugin/LibraryStateActions.cs": ['RefuseDesignFile(bundlePath, "bundle_path");', 'OutputFolderCore.RefuseDesignFile(path, "path");'],
        "Etch.Plugin/BomActions.cs": ['RefuseDesignFile(output, "output_path");'],
        "Etch.Plugin/SheetDrawingPlanActions.cs": ['RefuseDesignFile(output, "output_path");', 'RefuseDesignFile(path, "netlist_path");'],
        "Etch.ProviderData/ProviderDocuments.cs": ["WriteBundleFromParts(string path"],
    }
    for file, needles in expectations.items():
        text = (NATIVE / file).read_text()
        for needle in needles:
            assert needle in text, (file, needle)
    documents = (NATIVE / "Etch.ProviderData" / "ProviderDocuments.cs").read_text()
    bundle = documents[documents.index("private static void WriteBundleFromParts"):]
    assert bundle.index("RefuseDesignFile(path") < bundle.index("File.Create(temporary)")
    library = (NATIVE / "Etch.Plugin" / "LibraryStateActions.cs").read_text()
    copy = library.index("File.Copy(observation.CachePath, bundlePath, true)")
    assert library.rindex('RefuseDesignFile(bundlePath, "bundle_path")', 0, copy) > copy - 400


# --------------------------------------------------------------------------- task 4: C# leftovers (finding 7)

def test_calibration_candidate_check_is_anchored_at_a_work_root():
    text = (NATIVE / "Etch.Plugin" / "LibraryModelActions.cs").read_text()
    body = text[text.index("static void RequireCalibrationCandidatePath"):text.index("static void CloseDocument")]
    assert "full.Contains(marker" not in body                              # old: the name anywhere in the path
    assert 'EtchPaths.HasRootSegment(full, "canaries\\\\" + name)' in body


def test_legacy_variant_apply_writes_only_canary_seeds():
    text = (NATIVE / "Etch.Plugin" / "VariantActions.cs").read_text()
    body = text[text.index("internal static object Apply"):]
    assert body.index('HasRootSegment(System.IO.Path.GetFullPath(path), "canaries")') < body.index("RequiredString(parameters, \"expected_sha256\")")
    assert "VARIANT_APPLY_CANARY_ONLY" in body


def test_zero_change_applies_consume_the_approval():
    # Install test finding: a sealed apply of a zero-operation plan returned approval_consumed=false and could repeat.
    for file in ("PcbEcoStateActions.cs", "ProjectOptionsActions.cs", "AnnotationSwapActions.cs"):
        text = (NATIVE / "Etch.Plugin" / file).read_text()
        body = text[text.index("private static object NoOp("):]
        body = body[:body.index("\n    }\n")]
        assert "ApprovalAttributionActions.Commit(attribution" in body, file
        assert "approval_consumed = false" not in body, file


# --------------------------------------------------------------------------- task 5: failed upgrade (S7 Flag 7)

def test_upgrade_stages_new_folders_and_restores_the_old_ones():
    install_delete = ISS[ISS.index("[InstallDelete]"):ISS.index("[UninstallDelete]")]
    assert 'Name: "{app}\\python"\n' not in install_delete and 'Name: "{app}\\plugin"\n' not in install_delete
    assert '{app}\\python.new' in install_delete
    assert 'DestDir: "{app}\\python.new"' in ISS and 'DestDir: "{app}\\plugin.new"' in ISS
    configure = ISS[ISS.index("procedure ConfigureEtch();"):ISS.index("function NeedsAddPath")]
    assert configure.index("SwapDir('python'") < configure.index("RunEtchSteps();") < configure.index("except")
    assert "RestoreDir('python', PythonOld, PythonNew);" in configure and "RaiseException(GetExceptionMessage);" in configure
    assert configure.index("except") < configure.index("DelTree(ExpandConstant('{app}\\python.old')")
    uninstall = ISS[ISS.index("[UninstallDelete]"):ISS.index("[Files]")]
    assert 'Name: "{app}\\python"' in uninstall and 'Name: "{app}\\python.old"' in uninstall


# --------------------------------------------------------------------------- task 6: hash-pinned dependencies (S7 Flag 3)

def _wheel(tmp_path: Path, requires: list[str]) -> Path:
    path = tmp_path / "etch_for_altium-9.9.9-py3-none-any.whl"
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr("etch_for_altium-9.9.9.dist-info/METADATA",
                         "Metadata-Version: 2.1\nName: etch-for-altium\n" + "".join(f"Requires-Dist: {line}\n" for line in requires))
    return path


def test_installer_dependencies_are_pinned_by_version_and_hash(tmp_path):
    import check_installer_inputs as check   # scripts/ on sys.path below
    wheel = _wheel(tmp_path, ["Pillow>=10", "resvg-py<0.6,>=0.5", "altium-monkey>=1; extra == \"fixtures\""])
    assert check.check_requirements(wheel) == {"pillow": "13.0.0", "resvg-py": "0.5.0"}
    unpinned = tmp_path / "req.txt"
    unpinned.write_text("pillow>=10\nresvg-py==0.5.0 --hash=sha256:" + "0" * 64 + "\n")
    with pytest.raises(check.Refused, match="REQUIREMENT_UNPINNED"):
        check.check_requirements(wheel, unpinned)
    with pytest.raises(check.Refused, match="DEPENDENCY_UNPINNED"):
        check.check_requirements(_wheel(tmp_path, ["Pillow>=10", "resvg-py>=0.5", "numpy"]))
    build = (ROOT / "scripts" / "build-installer.ps1").read_text()
    assert "--require-hashes --no-deps --only-binary=:all:" in build and "-r $requirements" in build
    assert "--target $sitePackages $stagedWheel}" in build and "--no-deps --no-index" in build


def test_pinned_versions_satisfy_the_wheel_ranges(tmp_path):
    import check_installer_inputs as check
    pyproject = (ROOT / "pyproject.toml").read_text()
    assert '"Pillow>=10"' in pyproject and '"resvg-py>=0.5,<0.6"' in pyproject
    pins = check.check_requirements(_wheel(tmp_path, ["Pillow>=10", "resvg-py>=0.5,<0.6"]))
    assert int(pins["pillow"].split(".")[0]) >= 10 and pins["resvg-py"].startswith("0.5.")


@pytest.fixture(autouse=True)
def _scripts_on_path(monkeypatch):
    monkeypatch.syspath_prepend(str(ROOT / "scripts"))


# --------------------------------------------------------------------------- task 7: two-account elevation (S7 Flag 4)

def test_installer_writes_the_config_as_the_user_who_started_setup():
    assert '#define UserConfigArgs "setup --user-config-only"' in ISS
    steps = ISS[ISS.index("procedure RunEtchSteps();"):ISS.index("// Upgrade safety.")]
    user = steps.index("Params := '{#EtchCli} {#UserConfigArgs}';")
    assert "ExecAsOriginalUser(PythonExe(), Params" in steps[user:user + 300]
    assert user < steps.index("{#SetupArgs}")
    assert etch_cli.build_parser().parse_args(["setup", "--user-config-only"]).user_config_only


def test_user_config_only_writes_only_this_users_config(fake_altium, monkeypatch):  # noqa: F811
    monkeypatch.setattr(etch_setup, "detect_altium", lambda builds=None: pytest.fail("touched Altium"))
    result = etch_setup.setup(_args(user_config_only=True), log=lambda line: None,
                              script_runner=lambda *a: pytest.fail("ran a script"))
    assert result["status"] == "configured"
    assert (fake_altium.root / "cfg" / "config.json").read_text().strip().replace(" ", "").replace("\n", "") == '{"mode":"local"}'


# --------------------------------------------------------------------------- task 8: --no-start exits 0 (S7 Flag 6)

def test_setup_no_start_exits_zero_without_a_listener(fake_altium, monkeypatch):  # noqa: F811
    archive = _zip(fake_altium)
    builds = fake_altium.builds
    real_detect = etch_setup.detect_altium
    monkeypatch.setattr(etch_setup, "detect_altium", lambda found=None: real_detect(builds))
    monkeypatch.setattr(etch_setup, "installed_receipt", lambda path=None: {})
    monkeypatch.setattr(etch_setup, "altium_running", lambda: False)
    monkeypatch.setattr(etch_setup, "is_admin", lambda: True)
    real_setup = etch_setup.setup        # the CLI passes no script_runner: bind a stub (the default is bound at def time)
    monkeypatch.setattr(etch_setup, "setup", lambda args, **kw: real_setup(args, script_runner=lambda s, a: {"status": "installed"}, **kw))
    monkeypatch.setattr(etch_setup, "start_altium", lambda altium: pytest.fail("--no-start started Altium"))
    monkeypatch.setenv("ETCH_SERVER_CONFIG", str(fake_altium.root / "missing" / "server.json"))
    code = etch_cli.main(["setup", "--no-start", "--plugin-zip", str(archive), "--altium", "26", "--wait", "0"])
    assert code == 0


# --------------------------------------------------------------------------- install test follow-ups

def test_stale_dev_staging_tree_is_removed(tmp_path):
    base = tmp_path / "Etch"
    for folder in (base / "incoming" / "etch-dev" / "src" / "windows", base / "incoming-instances" / "b" / "src"):
        folder.mkdir(parents=True)
        (folder / "x.ps1").write_text("# planted")
    (base / "incoming" / "etch-dev" / "last-install.json").write_text("{}")
    calls, steps = [], []

    def runner(command, **_):
        calls.append(command)
        shutil.rmtree(command[-1])

    removed = etch_setup.remove_legacy_dev_stages(dry_run=False, step=steps.append, base=base, runner=runner)
    assert len(removed) == 2 and all(command[:6] == ["cmd.exe", "/d", "/c", "rd", "/s", "/q"] for command in calls)
    assert not (base / "incoming" / "etch-dev" / "src").exists() and (base / "incoming" / "etch-dev" / "last-install.json").exists()
    for name in ("etch-dev-install-host", "etch-dev-reload"):
        text = _ps(name)
        assert "\nRemove-EtchLegacyDevStage\n" in text and "rd /s /q" in text


def test_stale_dev_stage_below_a_link_is_refused(tmp_path):
    target = tmp_path / "elsewhere" / "etch-dev"
    (target / "src").mkdir(parents=True)
    base = tmp_path / "Etch"
    (base / "incoming").mkdir(parents=True)
    (base / "incoming" / "etch-dev").symlink_to(target, target_is_directory=True)
    with pytest.raises(SetupError) as refused:
        etch_setup.remove_legacy_dev_stages(dry_run=False, step=lambda line: None, base=base,
                                            runner=lambda *a, **k: pytest.fail("removed through a link"))
    assert refused.value.code == "LEGACY_DEV_STAGE_LINK"


def test_from_source_refuses_a_running_altium_before_building(monkeypatch, tmp_path):
    monkeypatch.setattr(etch_setup, "check_source_root", lambda *a, **k: None)
    monkeypatch.setattr(etch_setup, "build_from_source", lambda *a, **k: pytest.fail("built while Altium runs"))
    altium = types.SimpleNamespace(system=str(tmp_path), executable="X2.exe", extension_root=str(tmp_path))
    with pytest.raises(SetupError) as refused:
        etch_setup._install_and_configure(types.SimpleNamespace(allow_writable_source=False), altium, {}, receipt={},
                                          from_source=True, dry=False, running=True, log=lambda line: None,
                                          step=lambda line: None, doctor=None, script_runner=None, cleanup=[])
    assert refused.value.code == "ALTIUM_RUNNING"


def test_deploy_worker_refusal_names_the_writable_folder():
    text = _ps("deploy-managed-worker")
    assert 'throw "Refusing SourceRoot ${SourceRoot} in an elevated session' not in text
    assert '"-BuildOutput $BuildOutput"' in text and "Refusing $($checked -join ' and ')" in text


def test_no_code_line_starts_like_a_preprocessor_directive():
    # ISPP reads every line starting with # as a directive; a wrapped `#13#10 + ...` broke the compile.
    code = ISS[ISS.index("[Code]"):]
    assert not [line for line in code.splitlines() if re.match(r"\s*#\d", line)]
    directives = [line.strip().split()[0] for line in ISS.splitlines() if line.lstrip().startswith("#")]
    assert set(directives) <= {"#define", "#ifndef", "#error", "#endif", "#if"}
