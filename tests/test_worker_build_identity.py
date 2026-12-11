"""WORKER-BUILD-SHA: the worker's source commit, dirty flag, build kind and build time are stamped at build time
and reported by system.ping (result.worker.build) and /v1/health (worker.build), never read from git at run time."""
from __future__ import annotations

import io
import json
import tarfile
from pathlib import Path

from etch_for_altium import etch_ops

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native" / "managed-plugin" / "src"


def test_ping_reply_schema_has_worker_build() -> None:
    results = json.loads((ROOT / "generated" / "reply-schemas.json").read_text("utf-8"))["results"]
    build = results["system.ping"]["result"]["properties"]["worker"]["properties"]["build"]
    assert set(build["properties"]) == {"commit", "dirty", "kind", "built_at", "sdk", "ref_packs"}


def test_identity_is_stamped_into_plugin_and_worker() -> None:
    targets = (SRC / "BuildIdentity.targets").read_text("utf-8")
    for key in ("EtchBuildCommit", "EtchBuildDirty", "EtchBuildKind", "EtchBuildTimeUtc", "EtchBuildSdk",
                "EtchBuildRefPacks"):
        assert f'<AssemblyMetadata Include="{key}"' in targets
    for project in ("Etch.Plugin/Etch.Plugin.csproj", "Etch.Worker/Etch.Worker.csproj"):
        assert '<Import Project="..\\BuildIdentity.targets" />' in (SRC / project).read_text("utf-8")
    assert 'Link="BuildIdentity.cs"' in (SRC / "Etch.Worker" / "Etch.Worker.csproj").read_text("utf-8")
    reader = (SRC / "Etch.Plugin" / "BuildIdentity.cs").read_text("utf-8")
    assert "AssemblyMetadataAttribute" in reader and "git" not in reader.lower().replace("digit", "")


def test_ping_and_health_report_the_identity() -> None:
    actions = (SRC / "Etch.Plugin" / "ManagedActions.cs").read_text("utf-8")
    assert "worker = new { build = BuildIdentity.Read(typeof(ManagedActions).Assembly) }" in actions
    host = (SRC / "Etch.Plugin" / "ReloadableWorkerHost.cs").read_text("utf-8")
    assert "ReleaseWorkerSha256(), _active?.Identity));" in host
    assert "BuildIdentity.Read(_entryType.Assembly)" in host


def test_build_scripts_pass_the_kind() -> None:
    windows = ROOT / "windows"
    build = (windows / "build-plugin.ps1").read_text("utf-8")
    assert "etch-build-identity.json" in build and "@identityArgs" in build
    assert "$env:ETCH_BUILD_KIND = 'dev-reload'" in (windows / "etch-dev-reload.ps1").read_text("utf-8")
    assert "$env:ETCH_BUILD_KIND = 'host-install'" in (windows / "etch-dev-install-host.ps1").read_text("utf-8")
    assert "-BuildKind release" in (windows / "package-release.ps1").read_text("utf-8")


def test_dev_archive_carries_the_identity(tmp_path, monkeypatch) -> None:
    identity = {"commit": "0123456789abcdef0123456789abcdef01234567", "dirty": True}
    monkeypatch.setattr(etch_ops, "_build_identity", lambda: identity)
    monkeypatch.setattr(etch_ops, "DEV_SOURCES", ())
    monkeypatch.setattr(etch_ops, "re_overlay_root", lambda: None)
    monkeypatch.setattr(etch_ops.etch_site, "dev_server_keys", lambda: None)
    archive = tmp_path / "etch-dev.tar.gz"
    etch_ops._dev_archive(archive)
    with tarfile.open(archive) as tar:
        member = tar.extractfile("etch-build-identity.json")
        assert member is not None and json.load(io.TextIOWrapper(member, "utf-8")) == identity


def test_build_identity_reads_this_checkout() -> None:
    identity = etch_ops._build_identity()
    if identity is None:  # not a git checkout (sdist)
        return
    assert len(identity["commit"]) == 40 and isinstance(identity["dirty"], bool)


def test_toolchain_versions_are_stamped() -> None:
    """DET-BUILD5: the SDK and the resolved targeting packs (NETCore + WindowsDesktop ref) are in the identity."""
    targets = (SRC / "BuildIdentity.targets").read_text("utf-8")
    assert 'Value="$(NETCoreSdkVersion)"' in targets
    assert "@(ResolvedTargetingPack->'%(NuGetPackageId) %(NuGetPackageVersion)')" in targets
    assert "@(_EtchRefPack->Distinct(), '; ')" in targets
    assert 'BeforeTargets="GetAssemblyAttributes"' in targets
    reader = (SRC / "Etch.Plugin" / "BuildIdentity.cs").read_text("utf-8")
    assert 'Known("EtchBuildSdk")' in reader and 'Known("EtchBuildRefPacks")' in reader
