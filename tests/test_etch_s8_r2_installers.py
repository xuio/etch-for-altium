"""S8-R2 (re-review N1, N2, F5/F6 partials): the elevated installers protect a folder before they write into it,
never import a certificate from a file and never run a script from a folder a non-admin can write."""
from __future__ import annotations

from pathlib import Path

WINDOWS = Path(__file__).resolve().parents[1] / "windows"


def _read(name: str) -> str:
    return (WINDOWS / name).read_text()


def test_install_release_protects_programdata_before_it_copies_and_runs_from_the_verified_extraction():
    s = _read("install-release.ps1")
    # The work folder is created private (no New-Item into %TEMP%, which is C:\Windows\Temp for SYSTEM).
    assert "New-EtchPrivateFolder $work" in s and "New-Item -ItemType Directory -Force -Path $work" not in s
    assert "SetAccessRuleProtection($true,$false)" in s and "$info.Create($security)" in s
    protect = s.index("-ProtectRootsOnly -RuntimeUser $RuntimeUser")
    mkdir = s.index("$null=New-EtchDirectoryNoLink $releases")
    copy = s.index("Copy-Item -LiteralPath $payload -Destination $destination -Recurse")
    assert s.index("Expand-Archive -LiteralPath $verifiedPackage") < protect < mkdir < copy
    assert s.index("Assert-EtchNotLinked $releases") < copy and "ReparsePoint" in s
    # N2: the elevated scripts come from the private, verified extraction and are re-hashed right before they run.
    assert "Join-Path $destination 'windows\\install-plugin.ps1'" not in s
    assert "Join-Path $destination 'windows\\configure-managed-http-listener.ps1'" not in s
    assert "& (Get-EtchVerifiedScript $payload $manifest 'windows/install-plugin.ps1') -SourceRoot $destination" in s
    assert "& (Get-EtchVerifiedScript $payload $manifest 'windows/configure-managed-http-listener.ps1')" in s
    assert "changed after verification; nothing was run." in s
    assert s.index("Installed file differs from the verified package") < s.index("-SourceRoot $destination")
    assert "-InstallRoot elsewhere is for -StageOnly" in s


def test_offline_installer_never_trusts_a_root_ca_file_and_protects_before_writing():
    s = _read("install-offline-workstation.ps1")
    assert "Import-Certificate" not in s and "-FilePath $certPath" not in s
    assert "New-EtchPrivateFolder $work" in s and "New-Item -ItemType Directory -Force -Path $work" not in s
    protect = s.index("-ProtectRootsOnly -RuntimeUser $RuntimeUser")
    cert = s.index("'windows/new-managed-api-certificate.ps1')")
    assert protect < cert < s.index("& (Get-EtchVerifiedScript $source $releaseManifest 'windows/install-release.ps1') -PackagePath $release -ExpectedPackageSha256 $manifest.release_sha256 -RuntimeUser")
    # The receipt is written to the private work folder, the trusted root comes from LocalMachine\My itself.
    assert "$certReceipt=Join-Path $work 'api-certificate.json';$certPath=Join-Path $work 'api-certificate.cer'" in s
    assert "Get-Item -LiteralPath \"Cert:\\LocalMachine\\My\\$certificateThumbprint\"" in s
    assert "X509Store('Root','LocalMachine')" in s and "$machineCertificate.RawData" in s
    assert "-not $machineCertificate.HasPrivateKey" in s
    # No script runs from the extraction without a re-hash against release.json.
    assert "Join-Path $source 'windows\\" not in s
    assert s.index("Copy-EtchFileNoFollow (Join-Path $work $name) (Join-Path $EvidenceRoot $name)") > protect   # S8-R7: no-follow


def test_install_plugin_protect_roots_only_and_new_roots_are_born_protected():
    s = _read("install-plugin.ps1")
    assert "[switch]$ProtectRootsOnly" in s
    block = s[s.index("if($ProtectRootsOnly){"):s.index("$hrid = 'Etch.Plugin'")]
    assert "Protect-EtchTree -Root $programDataEtch" in block and "Protect-EtchTree -Root $DataRoot" in block
    assert "return" in block
    # No moment in which a new root inherits "Users: create" from C:\ or C:\ProgramData.
    assert "if(-not $plan.exists){New-Item" not in s
    assert "if(-not $plan.exists){New-EtchProtectedDirectory $Root $userSid $UserRights}" in s
    assert "SetOwner((New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'))" in s
    # Children of an existing root are listed again after the root is locked.
    locked = s.index("foreach($arguments in @($commands|Select-Object -First $rootCommandCount)){& $run $arguments}")
    assert locked < s.index("& $run @($child.FullName,'/reset','/T','/L','/Q')")


def test_rollback_release_runs_only_admin_owned_scripts_from_release_roots():
    s = _read("rollback-release.ps1")
    assert s.index("Assert-AdminOnlyFile $InstallReceipt 'Install receipt'") < s.index("$receipt=Get-Content")
    assert s.index("Assert-AdminOnlyFile $rollbackScript 'Rollback script'") < s.index("& $rollbackScript")
    assert "Assert-ReleaseRoot $receipt.release_root" in s and "Assert-ReleaseRoot $receipt.previous_release_root" in s
    assert "Join-Path $receipt.release_root 'windows" not in s
    assert "'C:\\ProgramData\\Etch\\backups\\managed-plugin'" in _read("uninstall-managed-plugin.ps1")


def test_start_managed_altium_takes_the_runtime_user_explicitly():
    s = _read("start-managed-altium.ps1")
    assert "Sort-Object SessionId|Select-Object -First 1" not in s
    assert "[string]$RuntimeUser=''" in s and "$user=Resolve-AltiumUser $RuntimeUser" in s
    assert "if($users.Count -ne 1){throw \"Pass -RuntimeUser" in s
    assert "if($sessions.Count -ne 1){throw" in s
    assert "-RuntimeUser $RuntimeUser -ForceClose" in _read("install-offline-workstation.ps1")


def test_dev_scripts_unpack_build_and_run_only_from_a_private_stage():
    for name in ("etch-dev-install-host.ps1", "etch-dev-reload.ps1"):
        s = _read(name)
        assert "tar -xzf $Archive" not in s and "New-Item -ItemType Directory -Force -Path $source" not in s, name
        create = s.index("New-EtchPrivateFolder $stage")
        copy = s.index("Copy-Item -LiteralPath $Archive -Destination $privateArchive")
        assert create < copy < s.index("tar -xzf $privateArchive -C $source"), name
        assert "changed while it was copied; nothing was unpacked." in s and "archive_sha256 = $archiveSha256" in s, name
        assert "SetAccessRuleProtection($true,$false)" in s, name
        first_run = s.index("& (Join-Path $source 'windows\\")
        assert s.index("tar -xzf $privateArchive") < first_run, name


def test_elevated_scripts_refuse_a_source_root_a_non_admin_can_change():
    run = _read("run-managed-plugin-install.ps1")
    assert "[switch]$AllowWritableSourceRoot" in run
    check = run.index("$writable=@(Get-EtchNonAdminWriters $SourceRoot)")
    assert check < run.index("& (Join-Path $SourceRoot 'windows\\install-plugin.ps1')")
    assert "if(-not $AllowWritableSourceRoot){throw \"Refusing SourceRoot" in run and "Write-Warning \"DEV: -AllowWritableSourceRoot" in run
    deploy = _read("deploy-managed-worker.ps1")
    assert "if(Test-EtchElevated){" in deploy and "[switch]$AllowWritableSourceRoot" in deploy
    assert deploy.index("$sourceWriters=@(Get-EtchNonAdminWriters $SourceRoot)") < deploy.index("& (Join-Path $SourceRoot 'windows\\build-plugin.ps1')")
    for text in (run, deploy):
        assert "ReparsePoint" in text and "DeleteSubdirectoriesAndFiles,Delete,ChangePermissions,TakeOwnership" in text
        assert "PropagationFlags]::InheritOnly" in text


def test_setup_unpack_folder_is_owner_only_before_anything_is_written(tmp_path, monkeypatch):
    import subprocess

    import pytest

    from etch_for_altium import etch_setup

    monkeypatch.setattr(etch_setup.tempfile, "tempdir", str(tmp_path))
    calls = []

    def icacls(args, **_):
        folder = Path(args[1])
        calls.append((args, sorted(folder.iterdir())))
        return subprocess.CompletedProcess(args, 0, "", "")

    folder = etch_setup.private_temp_dir("etch-plugin-", windows=True, runner=icacls)
    args, contents = calls[0]
    assert contents == [] and args[:4] == ["icacls", str(folder), "/inheritance:r", "/grant:r"]
    assert "*S-1-3-4:(OI)(CI)(F)" in args and not any("S-1-5-32-545" in a or "S-1-1-0" in a for a in args)

    def failing(args, **_):
        return subprocess.CompletedProcess(args, 5, "", "Access is denied.")

    with pytest.raises(etch_setup.SetupError) as refused:
        etch_setup.private_temp_dir("etch-plugin-", windows=True, runner=failing)
    assert refused.value.code == "STAGING_NOT_PRIVATE"

    def planted(args, **_):
        (Path(args[1]) / "install-plugin.ps1").write_text("evil")
        return subprocess.CompletedProcess(args, 0, "", "")

    with pytest.raises(etch_setup.SetupError):
        etch_setup.private_temp_dir("etch-plugin-", windows=True, runner=planted)
    assert sorted(p.name for p in tmp_path.iterdir()) == [folder.name]          # refused folders are removed
    source = (Path(etch_setup.__file__)).read_text()
    assert "folder = private_temp_dir(\"etch-plugin-\") if extract else None" in source
    assert "tempfile.mkdtemp(prefix=\"etch-plugin-\")" not in source
