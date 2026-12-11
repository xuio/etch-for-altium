"""The installer stops vouching for itself (SEC-001/F7), the release build has no test approvals (F11), the
install folders are restricted (F5) and the runtime user is chosen explicitly (F6)."""
import hashlib
import json
import re
import sys
import zipfile
from pathlib import Path

import pytest

from etch_for_altium import __version__, etch_mcp_catalog, etch_setup
from etch_for_altium import etch_product as product
from etch_for_altium.etch_setup import SetupError

ROOT = Path(__file__).resolve().parents[1]
WINDOWS = ROOT / "windows"
sys.path.insert(0, str(ROOT / "scripts"))
import stamp_release_pin  # noqa: E402


def _tree(root: Path, payload: bytes = b"plugin") -> Path:
    build = root / product.PLUGIN_BUILD_OUTPUT
    build.mkdir(parents=True)
    for name in product.PLUGIN_BINARIES:
        (build / name).write_bytes(name.encode() + payload)
    (root / product.PLUGIN_MANIFEST_DIR).mkdir(parents=True)
    for name in product.PLUGIN_MANIFESTS:
        (root / product.PLUGIN_MANIFEST_DIR / name).write_text(name)
    surface = root / product.PLUGIN_SURFACE_OUTPUT        # compiled against the pinned reference set
    surface.parent.mkdir(parents=True)
    surface.write_text(json.dumps({"compiled_against": {"altium_version": product.ALTIUM_COMPILE_TARGET}}))
    (root / "config").mkdir()
    (root / "config" / product.DIALOG_POLICY).write_text("{}")
    (root / "windows").mkdir()
    for name in (product.INSTALL_SCRIPT, etch_setup.UNINSTALL_SCRIPT, product.DIALOG_RECOVERY_SCRIPT):
        (root / name).write_text("# " + name)
    return root


def _release(tmp_path: Path, name: str = "real", payload: bytes = b"plugin") -> tuple[Path, dict]:
    out = tmp_path / name / f"etch-plugin-{__version__}.zip"
    manifest = etch_setup.package(out, root=_tree(tmp_path / f"{name}-tree", payload), altium_version="26.10.1.5")
    return out, manifest


def _no_extract(monkeypatch):
    monkeypatch.setattr(etch_setup.tempfile, "mkdtemp", lambda **kw: pytest.fail("extracted before authentication"))


# --------------------------------------------------------------------------- 1. the zip cannot vouch for itself

def test_swapped_zip_with_recomputed_sidecar_is_refused_before_extraction(tmp_path, monkeypatch):
    """The SEC-001 attack: replace the zip and its .sha256. The old code read the sidecar and ran the zip's installer."""
    real, manifest = _release(tmp_path)
    pin = {"sha256": manifest["zip_sha256"]}                       # what the release wheel carries
    evil, _ = _release(tmp_path, "evil", b"attacker")
    sidecar = evil.with_name(evil.name + ".sha256")
    assert sidecar.read_text().split()[0] == hashlib.sha256(evil.read_bytes()).hexdigest()   # consistent sidecar
    _no_extract(monkeypatch)
    with pytest.raises(SetupError) as error:
        etch_setup.verify_package(evil, pin=pin)
    assert error.value.code == "PACKAGE_HASH_MISMATCH" and "release digest" in str(error.value)
    with pytest.raises(SetupError) as error:                       # no pin (source checkout): sidecar not trusted
        etch_setup.verify_package(evil, pin=None)
    assert error.value.code == "PACKAGE_UNVERIFIED" and "not trusted" in str(error.value)
    assert "gh attestation verify" in error.value.hint or "SECURITY.md" in error.value.hint


def test_pinned_zip_installs_and_explicit_sha256_is_the_only_override(tmp_path):
    real, manifest = _release(tmp_path)
    verified, folder = etch_setup.verify_package(real, pin={"sha256": manifest["zip_sha256"]})
    assert folder is not None and (folder / product.INSTALL_SCRIPT).is_file() and verified["etch_version"] == __version__
    lines = []
    etch_setup.verify_package(real, expected_sha256=manifest["zip_sha256"].upper(), pin={"sha256": "0" * 64},
                              extract=False, log=lines.append)
    assert any("overrides" in line for line in lines)
    with pytest.raises(SetupError, match="64-digit hex"):
        etch_setup.verify_package(real, expected_sha256="abc", pin=None, extract=False)


def test_allow_unverified_is_loud_and_checks_only_integrity(tmp_path):
    real, _ = _release(tmp_path)
    lines = []
    etch_setup.verify_package(real, allow_unverified=True, pin=None, extract=False, log=lines.append)
    assert any(line.startswith("WARNING: --allow-unverified") and "NOT authenticated" in line for line in lines)
    lines.clear()
    etch_setup.verify_package(real, allow_unverified=True, pin={"sha256": "0" * 64}, extract=False, log=lines.append)
    assert any("ignores the plugin digest" in line for line in lines) and any("NOT authenticated" in line for line in lines)
    real.with_name(real.name + ".sha256").write_text("0" * 64 + "  x\n")
    with pytest.raises(SetupError, match="does not match its .sha256 sidecar"):
        etch_setup.verify_package(real, allow_unverified=True, pin=None, extract=False, log=lines.append)


def test_zip_of_another_version_is_refused_with_a_clear_message(tmp_path, monkeypatch):
    real, manifest = _release(tmp_path)
    monkeypatch.setattr(etch_setup, "__version__", "9.9.9")
    _no_extract(monkeypatch)
    with pytest.raises(SetupError) as error:                       # pinned by etch 9.9.9, zip of the current version
        etch_setup.verify_package(real, pin={"sha256": "1" * 64})
    assert error.value.code == "PACKAGE_VERSION_MISMATCH" and f"etch {__version__}" in str(error.value)
    assert "this is etch 9.9.9" in str(error.value) and f"etch-for-altium=={__version__}" in error.value.hint
    monkeypatch.undo()
    monkeypatch.setattr(etch_setup, "__version__", "9.9.9")
    with pytest.raises(SetupError) as error:                       # right bytes (--sha256), wrong version
        etch_setup.verify_package(real, expected_sha256=manifest["zip_sha256"], pin=None)
    assert error.value.code == "PACKAGE_VERSION_MISMATCH"


def test_release_pin_reads_only_a_valid_pin_of_this_version(tmp_path):
    assert etch_setup.release_pin(tmp_path / "absent.json") is None
    good = tmp_path / "pin.json"
    good.write_text(json.dumps({"schema": etch_setup.RELEASE_PIN_SCHEMA, "etch_version": __version__, "sha256": "a" * 64}))
    assert etch_setup.release_pin(good)["sha256"] == "a" * 64
    for bad in ({"schema": etch_setup.RELEASE_PIN_SCHEMA, "etch_version": "0.0.1", "sha256": "a" * 64},
                {"schema": etch_setup.RELEASE_PIN_SCHEMA, "etch_version": __version__, "sha256": "xyz"}):
        good.write_text(json.dumps(bad))
        with pytest.raises(SetupError, match="RELEASE_PIN_INVALID|invalid"):
            etch_setup.release_pin(good)
    assert not (ROOT / "src/etch_for_altium" / etch_setup.RELEASE_PIN).exists()   # never committed; stamped in CI
    assert "src/etch_for_altium/release-pin.json" in (ROOT / ".gitignore").read_text()
    assert '"release-pin.json"' in (ROOT / "pyproject.toml").read_text()


def test_stamp_script_pins_only_a_release_zip_of_the_wheel_version(tmp_path):
    dev, manifest = _release(tmp_path, "dev", b"test.host.modal")          # a dev build carries the channel
    assert manifest["test_host_approvals"] is True
    with pytest.raises(SystemExit, match="test_host_approvals=false"):
        stamp_release_pin.pin_for(dev, __version__)
    release = tmp_path / "rel" / f"etch-plugin-{__version__}.zip"
    built = etch_setup.package(release, root=_tree(tmp_path / "rel-tree"), altium_version="26.10.1.5", release=True)
    assert built["test_host_approvals"] is False
    with pytest.raises(SystemExit, match="is etch"):
        stamp_release_pin.pin_for(release, "0.0.1")
    out = tmp_path / "release-pin.json"
    assert stamp_release_pin.main(["--zip", str(release), "--out", str(out)]) == 0
    assert etch_setup.release_pin(out)["sha256"] == built["zip_sha256"] == hashlib.sha256(release.read_bytes()).hexdigest()
    assert stamp_release_pin.main(["--zip", str(release), "--out", str(out), "--check"]) == 0


def test_powershell_installers_need_an_external_digest_before_unpacking():
    release = (WINDOWS / "install-release.ps1").read_text()
    assert "[string]$ExpectedPackageSha256=''" in release and "[switch]$AllowUnverified" in release
    assert release.index("if(-not $ExpectedPackageSha256 -and -not $AllowUnverified){throw") < release.index("Expand-Archive")
    copy, compare = release.index("Copy-Item -LiteralPath $PackagePath -Destination $verifiedPackage"), release.index("$packageSha256-ne$ExpectedPackageSha256")
    assert copy < compare < release.index("Expand-Archive -LiteralPath $verifiedPackage")
    assert "Expand-Archive -LiteralPath $PackagePath" not in release and "Write-Warning 'UNVERIFIED package" in release
    offline = (WINDOWS / "install-offline-workstation.ps1").read_text()
    assert offline.index("if(-not $ExpectedBundleSha256 -and -not $AllowUnverified){throw") < offline.index("Expand-Archive")
    assert offline.index("$bundleSha256-ne$ExpectedBundleSha256") < offline.index("Expand-Archive -LiteralPath $verifiedBundle")
    assert "Expand-Archive -LiteralPath $BundlePath" not in offline
    assert offline.count("-ExpectedPackageSha256 $manifest.release_sha256") == 2     # verify-only and install


def test_release_workflow_stamps_and_attests_every_asset():
    workflow = (ROOT / ".github/workflows/release.yml").read_text()
    assert re.search(r"actions/attest-build-provenance@[0-9a-f]{40}", workflow)
    assert all(re.search(rf"uses: {name}@[0-9a-f]{{40}}", workflow) for name in ("actions/checkout", "actions/setup-python"))
    assert "id-token: write" in workflow and "attestations: write" in workflow and "permissions:\n  contents: read" in workflow
    assert "scripts/stamp_release_pin.py --zip" in workflow and "wheel/*.whl\n            assets/*" in workflow
    assert "rm -f assets/*.sha256" in workflow and "isDraft" in workflow
    if (ROOT / "export-manifest.json").is_file():           # monorepo: the workflow is exported
        manifest = json.loads((ROOT / "export-manifest.json").read_text())
        assert ".github/workflows/*.yml" in manifest["include"]
    security = (ROOT / "SECURITY.md").read_text()
    assert "## Verify a release" in security and "gh attestation verify etch-plugin-" in security
    assert "not that the zip was built from this source" in security
    assert (ROOT / "docs/RELEASING.md").is_file()


# --------------------------------------------------------------------------- 2. release build without test approvals

def test_release_profile_drops_the_test_channel_and_refuses_it(tmp_path):
    targets = (ROOT / "native/managed-plugin/src/EtchReOverlay.targets").read_text()
    assert "<EtchTestHostApprovals Condition=\"'$(EtchReleaseBuild)' == 'true'\">false</EtchTestHostApprovals>" in targets
    assert targets.index("'$(EtchReleaseBuild)' == 'true'\">false") < targets.index("ETCH_TEST_HOST_APPROVALS</DefineConstants>")
    assert 'Name="EtchReleaseProfileGuard"' in targets and "must not compile the test-only host approval channel" in targets
    assert "-Release" in (WINDOWS / "package-release.ps1").read_text().split("build-plugin.ps1")[1].split("\n")[0]
    assert "\"-p:EtchReleaseBuild=$(if($Release){'true'}else{'false'})\"" in (WINDOWS / "build-plugin.ps1").read_text()
    package = (WINDOWS / "package-release.ps1").read_text()
    assert "Get-EtchTestChannelHits @($extension,$worker,$provider)" in package and "test_host_approvals=$false" in package
    root = _tree(tmp_path / "t")
    dll = root / product.PLUGIN_BUILD_OUTPUT / product.PLUGIN_DLL
    dll.write_bytes(b"\0" + "test.host.modal".encode("utf-16-le"))
    with pytest.raises(SetupError) as error:
        etch_setup.package(tmp_path / "x.zip", root=root, release=True)
    assert error.value.code == "PACKAGE_TEST_CHANNEL" and "-Release" in error.value.hint
    assert etch_setup.package(tmp_path / "dev.zip", root=root)["test_host_approvals"] is True   # dev builds keep it


def test_release_compiles_against_the_pinned_oldest_altium(tmp_path):
    """One release serves every supported Altium: it is built against the oldest one's reference set, never the
    installed Altium, and the zip records which Altium that was."""
    script = (WINDOWS / "build-plugin.ps1").read_text()
    assert f"$CompileTarget = '{product.ALTIUM_COMPILE_TARGET}'" in script
    assert "[string]$AltiumRefs = ''" in script and "$env:ETCH_ALTIUM_REFS" in script
    assert "A release build compiles against the pinned Altium $CompileTarget reference set, not an installed" in script
    assert "if ($Release -and $refsVersion -ne $CompileTarget)" in script and "is missing or incomplete" in script
    assert "@refs" in (WINDOWS / "package-release.ps1").read_text().split("build-plugin.ps1")[1].split("\n")[0]
    root = _tree(tmp_path / "t")
    ok = etch_setup.package(tmp_path / "ok.zip", root=root, release=True, altium_version="26.12.2.9")  # built on 26.12
    assert ok["altium_compiled_against"] == "26.10.1.5" and ok["altium_versions"] == ["26.10.1.5"]
    surface = root / product.PLUGIN_SURFACE_OUTPUT
    for compiled in ({"altium_version": "26.12.2.9"}, {"altium_version": "unknown"}, None):
        if compiled is None:
            surface.unlink()
        else:
            surface.write_text(json.dumps({"compiled_against": compiled}))
        with pytest.raises(SetupError) as error:
            etch_setup.package(tmp_path / "x.zip", root=root, release=True)
        assert error.value.code == "PACKAGE_ALTIUM_REFS" and "-AltiumRefs" in error.value.hint
    dev = etch_setup.package(tmp_path / "dev.zip", root=root)          # a dev build may use any Altium
    assert dev["altium_compiled_against"] is None and dev["altium_versions"] == []
    with zipfile.ZipFile(tmp_path / "ok.zip") as archive:          # the release workflow refuses a zip without it
        manifest = json.loads(archive.read("etch-plugin.json"))
    manifest["test_host_approvals"] = manifest["legacy_names"] = False
    manifest.pop("altium_compiled_against")
    with zipfile.ZipFile(tmp_path / "old.zip", "w") as archive:
        archive.writestr("etch-plugin.json", json.dumps(manifest))
    with pytest.raises(SystemExit, match="not the pinned 26.10.1.5 reference set"):
        stamp_release_pin.pin_for(tmp_path / "old.zip", manifest["etch_version"])


def test_release_compiles_against_the_pinned_draftsman_extension():
    """Draftsman lives outside System: the reference set carries the extension assembly of a pinned Altium, checked
    by sha256, and a release build refuses a set without it or with another file."""
    script = (WINDOWS / "build-plugin.ps1").read_text()
    assert f"$DraftsmanTarget = '{product.ALTIUM_DRAFTSMAN_REFERENCE}'" in script
    assert f"$DraftsmanSha256 = '{product.ALTIUM_DRAFTSMAN_SHA256}'" in script
    assert "Extensions\\Draftsman\\Altium.Designer.PcbDrawing.dll" in script
    assert "if ($Release -and $draftsmanSha -ne $DraftsmanSha256)" in script
    assert "} elseif ($Release) {\n        throw \"A release build compiles against the pinned Draftsman extension" in script
    assert '-p:EtchDraftsmanAssembly=$draftsman' in script and "@draftsmanArgs" in script


def _built_dlls() -> list[Path]:
    out = ROOT / "native/managed-plugin/src/Etch.Plugin/bin"
    return sorted(out.rglob("Etch.*.dll")) if out.is_dir() else []


@pytest.mark.skipif(not _built_dlls(), reason="no built plugin in this tree (verify.sh builds and cleans it)")
def test_built_plugin_matches_its_profile():
    """A string scan of whatever plugin build is present: a release build carries no test.host.* names."""
    hits = etch_setup.test_channel_hits(_built_dlls())
    profile = ROOT / "native/managed-plugin/src/Etch.Plugin/obj"
    release = any("EtchReleaseBuild=true" in path.read_text(errors="ignore") for path in profile.rglob("*.cache")) if profile.is_dir() else False
    assert not release or hits == []


def test_test_host_actions_are_mutating_and_refused_over_mcp():
    overlay = ROOT.parent / "etch-re-overlay/plugin/TestHostApproval.cs"
    if overlay.is_file():
        text = overlay.read_text()
        assert text.count("CapabilityMaturityCore.TestOnly, true,") == 3 and "CapabilityMaturityCore.TestOnly, false" not in text
    for action in ("test.host.deferred_save", "test.host.open_modified", "test.host.modal"):
        with pytest.raises(etch_mcp_catalog.PolicyRefusal, match="test-only host action"):
            etch_mcp_catalog.guard_action(action, {})


# --------------------------------------------------------------------------- 3. install folders (F5)

def test_install_plugin_restricts_data_and_admin_roots_before_writing_there():
    script = (WINDOWS / "install-plugin.ps1").read_text()
    assert "function Protect-EtchTree(" in script and "[string]$DataRoot = 'C:\\Etch'" in script
    protect = script.index("$null=Protect-EtchTree -Root $programDataEtch -RuntimeUser $RuntimeUser -UserRights RX -Keep @('Plugin') -Writable @('provider-assets')")
    assert protect < script.index("$null=Protect-EtchTree -Root $DataRoot -RuntimeUser $RuntimeUser -UserRights M") < script.index("Copy-EtchFileNoFollow $registry.FullName $backup")
    assert "$backupRoot = Join-Path $programDataEtch 'backups\\managed-plugin'" in script
    assert "[string]$ReceiptPath = 'C:\\ProgramData\\Etch\\receipts\\managed-plugin-install.json'" in script
    assert "[string]$HistoryRoot = 'C:\\ProgramData\\Etch\\managed-plugin-releases'" in script
    assert "already exists and is owned by" in script and "if($rootOwners -notcontains $state.owner){throw" in script
    assert "'/inheritance:r','/grant:r','*S-1-5-18:(OI)(CI)(F)','*S-1-5-32-544:(OI)(CI)(F)',\"*${userSid}:(OI)(CI)($UserRights)\"" in script
    assert "if($DryRun){return $plan}" in script and "data_root=(Protect-EtchTree -Root $DataRoot" in script
    assert product.INSTALL_RECEIPT == r"C:\ProgramData\Etch\receipts\managed-plugin-install.json"
    assert product.REGISTRY_BACKUP_DIR.startswith(r"C:\ProgramData\Etch")


def test_rollback_trusts_only_admin_owned_receipts_and_altium_registry_targets():
    script = (WINDOWS / "rollback-managed-plugin.ps1").read_text()
    assert script.index("Assert-AdminOnlyFile $ReceiptPath 'Rollback receipt'") < script.index("ConvertFrom-Json")
    assert "\\\\Extensions\\\\ExtensionsRegistry\\.xml$" in script and "$backup.StartsWith($backupRoot" in script
    assert script.index("Assert-AdminOnlyFile $backup 'Registry backup'") < script.index("$null=Copy-EtchFileNoFollow $backup $registry")
    assert "ReparsePoint" in script and "Copy-Item -LiteralPath $receipt.registry_backup" not in script


# --------------------------------------------------------------------------- 4. runtime user (F6)

ALICE, BOB, ADMIN = "PC\\alice", "PC\\bob", "PC\\admin"


@pytest.mark.parametrize("facts,expected", [
    ({"user": ALICE, "session": 2, "desktops": [{"session": 1, "user": BOB}, {"session": 2, "user": ALICE}]},
     (ALICE, "the invoking user")),                                            # old code: BOB (lowest session)
    ({"user": ADMIN, "session": 2, "desktops": [{"session": 1, "user": BOB}, {"session": 2, "user": ALICE}]},
     (ALICE, f"the desktop user of this session; setup runs elevated as {ADMIN}")),   # UAC with another admin
    ({"user": ALICE, "session": 0, "desktops": [{"session": 1, "user": "pc\\ALICE"}]}, (ALICE, "the invoking user")),
    ({"user": ALICE, "session": 0, "desktops": []}, (ALICE, "the invoking user")),
])
def test_runtime_user_defaults_to_the_invoking_user(facts, expected):
    assert etch_setup.choose_runtime_user(None, facts) == expected


@pytest.mark.parametrize("facts", [
    {"user": ADMIN, "session": 0, "desktops": [{"session": 1, "user": BOB}]},     # ssh as admin, bob at the console
    {"user": ADMIN, "session": 3, "desktops": [{"session": 3, "user": BOB}, {"session": 3, "user": ALICE}]},
    {},
])
def test_ambiguous_runtime_user_is_refused_without_the_flag(facts):
    with pytest.raises(SetupError) as error:
        etch_setup.choose_runtime_user(None, facts)
    assert error.value.code in ("RUNTIME_USER_AMBIGUOUS", "RUNTIME_USER_UNKNOWN") and "--runtime-user" in error.value.hint
    assert etch_setup.choose_runtime_user(BOB, facts) == (BOB, "--runtime-user")
    with pytest.raises(SetupError, match="DOMAIN"):
        etch_setup.choose_runtime_user("bob", facts)


def test_scripts_no_longer_pick_the_lowest_session_desktop():
    for name in ("install-plugin.ps1", "configure-managed-http-listener.ps1"):
        text = (WINDOWS / name).read_text()
        assert "Sort-Object SessionId" not in text, name
        assert "if($users.Count -ne 1){throw \"Pass -RuntimeUser" in text, name
    listener = (WINDOWS / "configure-managed-http-listener.ps1").read_text()
    assert "[string]$RuntimeUser=''" in listener and "$user=Resolve-ListenerUser $RuntimeUser" in listener
    assert "@('S-1-5-18','S-1-5-32-544') -contains $owner){return $fromReceipt}" in listener
    release = (WINDOWS / "install-release.ps1").read_text()
    assert "-ReceiptPath $pluginReceipt -RuntimeUser $RuntimeUser" in release and "-RuntimeUser $RuntimeUser `" in release


@pytest.mark.parametrize("profile", ["hybrid", "all"])
def test_test_host_actions_are_refused_on_every_mcp_route(monkeypatch, profile):
    from test_client_transport import Recorder, call
    recorder = Recorder(monkeypatch, profile=profile)
    recorder.raw.get_job.return_value = {"id": "j", "action": "test.host.deferred_save", "params": {}}
    routes = [("etch_exec", {"name": "test.host.deferred_save", "params": {}}),
              ("etch_exec_read", {"name": "test.host.modal", "params": {}}),
              ("etch_exec", {"name": "etch_submit", "params": {"action": "test.host.open_modified"}}),
              ("etch_exec", {"name": "etch_replay", "params": {"job_id": "j", "idempotency_key": "k"}})]
    if profile == "all":                                       # --all-tools: the raw tools are listed too
        routes += [("etch_submit", {"action": "test.host.deferred_save", "params": {}}),
                   ("etch_call", {"action": "test.host.modal"}),
                   ("etch_replay", {"job_id": "j", "idempotency_key": "k"})]
    for tool, arguments in routes:
        result = call(recorder.server, tool, arguments)
        assert result["isError"], (tool, arguments)
    assert not recorder.ran()


def test_no_build_compiles_pre_rename_names_and_packaging_refuses_them(tmp_path):
    """1.8.1: no build reads pre-rename names; packaging still refuses a binary that carries them."""
    targets = (ROOT / "native/managed-plugin/src/EtchReOverlay.targets").read_text()
    assert "EtchLegacyNames" not in targets and "ETCH_LEGACY_NAMES" not in targets
    props = ROOT.parent / "etch-overlay.props"
    assert not props.is_file() or "EtchLegacyNames" not in props.read_text()
    assert "('org.bal'+'dower')" in (WINDOWS / "package-release.ps1").read_text()
    prefix = "org.bal" "dower"
    for encoding in ("ascii", "utf-16-le"):
        root = _tree(tmp_path / encoding)
        (root / product.PLUGIN_BUILD_OUTPUT / "Etch.ProviderData.dll").write_bytes(b"\0" + (prefix + ".ecad.").encode(encoding))
        with pytest.raises(SetupError, match="pre-rename names") as error:
            etch_setup.package(tmp_path / f"{encoding}.zip", root=root, release=True)
        assert prefix in str(error.value)
        dev = etch_setup.package(tmp_path / f"{encoding}-dev.zip", root=root)
        assert dev["legacy_names"] is True and dev["test_host_approvals"] is False
        with pytest.raises(SystemExit, match="legacy_names=false"):
            stamp_release_pin.pin_for(tmp_path / f"{encoding}-dev.zip", __version__)


# --------------------------------------------------------------------------- embedded stamps are OS-independent

def test_embedded_stamps_are_written_with_lf_on_every_os():
    """WriteLinesToFile ends lines with Environment.NewLine: CRLF on the VM, LF on a Mac, so the embedded stamp
    resources (and the assembly hash) differed by toolchain host (DET-BUILD4). Both stamps use the LF-only task."""
    src = ROOT / "native/managed-plugin/src"
    task = (src / "EtchLfFile.targets").read_text()
    assert 'TaskName="EtchWriteLfFile"' in task and "RoslynCodeTaskFactory" in task
    assert '"\\n"' in task and "Environment.NewLine" not in task
    for name, stamp in (("NativeBuildStamp.targets", "native-build-stamp.txt"), ("EtchReOverlay.targets", "re-overlay-stamp.txt")):
        targets = (src / name).read_text()
        assert '<Import Project="EtchLfFile.targets" Condition="\'$(_EtchLfFileImported)\' != \'true\'" />' in targets
        writer = targets.split(stamp)[0].rsplit("<", 1)[1]
        assert writer.startswith("EtchWriteLfFile "), (name, writer[:40])
        assert "<WriteLinesToFile" not in targets
