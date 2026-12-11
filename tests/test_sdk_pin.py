"""DET-BUILD7: the .NET SDK is pinned where byte identity matters, not repo-wide.

No global.json in the repository (it would bind every developer and gate build to one SDK; etch setup accepts any
.NET 8+ SDK). scripts/check_deterministic_build.sh and the release build (windows/build-plugin.ps1 -Release) select
SDK 8.0.424 explicitly, print the SDK they use and fail with a clear message without it; the build stamp records the
SDK (EtchBuildSdk), so a recorded dll hash names one build.
"""
from __future__ import annotations

import os
import re
import subprocess
import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PINNED_SDK = "8.0.424"
CHECK = ROOT / "scripts" / "check_deterministic_build.sh"
BUILD = ROOT / "windows" / "build-plugin.ps1"


def test_no_repo_wide_global_json() -> None:
    assert not (ROOT / "global.json").exists()


def test_check_script_pins_the_sdk_in_its_scratch_dir() -> None:
    text = CHECK.read_text("utf-8")
    assert f"pinned_sdk={PINNED_SDK}" in text
    assert '"rollForward":"disable"' in text and "ETCH_SDK_ROOT" in text
    assert 'echo "sdk $sdk' in text and "DET_BUILD rc=2 sdk=missing" in text


def test_release_build_pins_the_sdk_and_every_build_prints_it() -> None:
    text = BUILD.read_text("utf-8")
    assert f"$PinnedSdk = '{PINNED_SDK}'" in text
    assert "if ($Release)" in text and '"rollForward":"disable"' in text
    assert "ETCH_BUILD_SDK:" in text


def test_build_stamp_records_the_sdk() -> None:
    targets = (ROOT / "native" / "managed-plugin" / "src" / "BuildIdentity.targets").read_text("utf-8")
    assert '<AssemblyMetadata Include="EtchBuildSdk" Value="$(NETCoreSdkVersion)" />' in targets


@pytest.mark.skipif(sys.platform == "win32", reason="bash script with a fake dotnet")
def test_check_script_fails_clearly_without_the_pinned_sdk(tmp_path: Path) -> None:
    root = tmp_path / "sdk"
    root.mkdir()
    fake = root / "dotnet"
    fake.write_text("#!/bin/sh\n[ \"$1\" = --list-sdks ] && echo '10.0.302 [x]' && exit 0\n"
                    "echo 'A compatible .NET SDK was not found.' >&2; exit 145\n", "utf-8")
    fake.chmod(0o755)
    env = dict(os.environ, ETCH_SDK_ROOT=str(root))
    done = subprocess.run(["bash", str(CHECK), str(tmp_path / "scratch")], env=env, capture_output=True, text=True,
                          timeout=60)
    assert done.returncode == 2
    assert "DET_BUILD rc=2 sdk=missing" in done.stdout and PINNED_SDK in done.stdout
    assert not (tmp_path / "scratch" / "a").exists()


def test_pinned_sdk_matches_the_net8_target() -> None:
    props = (ROOT / "native" / "managed-plugin" / "src" / "Directory.Build.props").read_text("utf-8")
    frameworks = set(re.findall(r"net(\d+)\.0", props + "".join(
        p.read_text("utf-8") for p in (ROOT / "native" / "managed-plugin" / "src").glob("*/*.csproj"))))
    assert frameworks == {PINNED_SDK.split(".")[0]}
