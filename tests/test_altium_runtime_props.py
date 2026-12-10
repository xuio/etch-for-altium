"""The plugin and worker compile for the .NET runtime of the Altium reference set they are built against
(src/AltiumRuntime.props): Altium 26.12 ships .NET 10 assemblies (System.Runtime 10.0) that a net8.0 compilation
cannot reference (CS1705; the surface manifest saw every Altium call as an invalid operation)."""
import os
from pathlib import Path
import shutil
import subprocess

import pytest

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"


def _framework(project: str, system: Path, *extra: str) -> str:
    result = subprocess.run(
        ["dotnet", "msbuild", str(SRC / project), "-getProperty:TargetFramework", f"-p:AltiumSystem={system}",
         "-p:EnableWindowsTargeting=true", *extra],
        capture_output=True, text=True, timeout=120, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
    )
    assert result.returncode == 0, result.stdout + result.stderr
    return result.stdout.strip()


def _reference_set(tmp_path: Path, marker: bytes | None) -> Path:
    system = tmp_path / "System"
    system.mkdir()
    if marker is not None:   # the attribute blob as it sits in the binary metadata, between other bytes
        (system / "Altium.SDK.dll").write_bytes(b"MZ\x90\x00" + b"\x00" * 64 + b"\x01\x00\x19" + marker + b"\x01\x00T\x0e")
    return system


@pytest.mark.parametrize("project", ["Etch.Worker/Etch.Worker.csproj", "Etch.Plugin/Etch.Plugin.csproj"])
@pytest.mark.parametrize("marker,expected", [
    (b".NETCoreApp,Version=v10.0", "net10.0-windows"),
    (b".NETCoreApp,Version=v8.0", "net8.0-windows"),
    (None, "net8.0-windows"),
])
def test_target_framework_follows_altium_runtime(tmp_path, project, marker, expected):
    if not shutil.which("dotnet"):
        pytest.skip("requires dotnet")
    assert _framework(project, _reference_set(tmp_path, marker)) == expected


def test_runtime_override_wins(tmp_path):
    if not shutil.which("dotnet"):
        pytest.skip("requires dotnet")
    system = _reference_set(tmp_path, b".NETCoreApp,Version=v10.0")
    assert _framework("Etch.Worker/Etch.Worker.csproj", system, "-p:EtchAltiumRuntime=net8.0") == "net8.0-windows"


def test_real_reference_sets_when_present():
    """On a machine with the maintainer reference sets: 26.10.1.5 stays net8.0, 26.12.2.9 needs net10.0."""
    if not shutil.which("dotnet"):
        pytest.skip("requires dotnet")
    sets = {"26.10.1.5": "net8.0-windows", "26.12.2.9": "net10.0-windows"}
    present = {v: f for v, f in sets.items() if (Path.home() / "altium-static" / v / "System/Altium.SDK.dll").exists()}
    if not present:
        pytest.skip("no Altium reference set on this machine")
    for version, expected in present.items():
        assert _framework("Etch.Worker/Etch.Worker.csproj", Path.home() / "altium-static" / version / "System") == expected


def test_worker_copy_follows_target_framework():
    # The plugin copies the reloadable worker from the worker's output for the same framework, not a fixed net8 path.
    project = (SRC / "Etch.Plugin/Etch.Plugin.csproj").read_text(encoding="utf-8")
    assert "net8.0-windows" not in project.split('Name="CopyReloadableWorker"', 1)[1].split("</Target>", 1)[0]


def test_build_output_is_the_newest_framework_folder(tmp_path):
    from etch_for_altium import etch_product as product
    from etch_for_altium.etch_setup import plugin_build_output

    release = tmp_path / product.PLUGIN_BUILD_OUTPUT
    assert plugin_build_output(tmp_path) == release                      # nothing built yet: the released layout
    for index, name in enumerate(("net8.0-windows", "net10.0-windows")):
        (release.parent / name).mkdir(parents=True, exist_ok=True)
        dll = release.parent / name / product.PLUGIN_DLL
        dll.write_bytes(b"x")
        os.utime(dll, ns=(10**18 + index, 10**18 + index))
    assert plugin_build_output(tmp_path) == release.parent / "net10.0-windows"
    (release.parent / "net9.0-windows").mkdir()                          # a folder without a plugin is not a build
    os.utime(release / product.PLUGIN_DLL, ns=(10**18 + 5, 10**18 + 5))  # a later 26.10 build wins again
    assert plugin_build_output(tmp_path) == release


@pytest.mark.parametrize("script", ["build-plugin.ps1", "deploy-managed-worker.ps1", "install-plugin.ps1",
                                    "etch-dev-install-host.ps1"])
def test_dev_scripts_find_the_framework_folder_the_build_wrote(script):
    text = (ROOT / "windows" / script).read_text(encoding="utf-8")
    assert "'net*-windows'" in text and "LastWriteTimeUtc" in text
    assert "Release\\net8.0-windows'" not in text
