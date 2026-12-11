"""The Release ProviderDataCli (`etch.dll`) for tests that drive the C# checkers: built here when it is missing or
older than its sources, so a stale binary can never make such a test pass silently. Without the .NET SDK on PATH
those tests skip with that reason (a Python-only checkout); a failed build still fails."""
import json
import os
import shutil
import subprocess
import tempfile
from pathlib import Path

import pytest

from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin"
PROJECT = NATIVE / "tools/ProviderDataCli/ProviderDataCli.csproj"
CLI = NATIVE / "tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
SOURCES = (NATIVE / "src/Etch.ProviderData", NATIVE / "tools/ProviderDataCli")
#: Single plugin files the CLI compiles in (Link items in ProviderDataCli.csproj).
LINKED = (NATIVE / "src/Etch.Plugin/StepSemanticIdentity.cs",)


def _newest_source() -> float:
    files = [path for folder in SOURCES for pattern in ("*.cs", "*.csproj")
             for path in folder.rglob(pattern) if "/bin/" not in str(path) and "/obj/" not in str(path)] + list(LINKED)
    return max(path.stat().st_mtime for path in files)


def build_command() -> list[str]:
    """The Release build; with ETCH_OVERLAY_DIR naming a private overlay (its etch-overlay.props), the build keeps
    it, like a dev build, so a staleness rebuild never drops the overlay verbs."""
    command = ["dotnet", "build", str(PROJECT), "-c", "Release", "-p:EnableWindowsTargeting=true",
               "-p:NuGetAudit=false", "--ignore-failed-sources", "-v", "q", "-nologo"]
    overlay = os.environ.get("ETCH_OVERLAY_DIR", "").strip()
    props = Path(overlay).expanduser() / "etch-overlay.props" if overlay else None
    if props is not None and props.is_file():
        command.append(f"-p:EtchOverlayProps={props}")
    return command


def _fresh() -> bool:
    return CLI.exists() and CLI.stat().st_mtime >= _newest_source()


def ensure_cli() -> Path:
    if _fresh():
        return CLI
    if shutil.which("dotnet") is None:
        pytest.skip("ProviderDataCli is missing or stale and the .NET 8 SDK (dotnet) is not on PATH")
    with tool_lock(PROJECT):
        # Another xdist worker may have built it while this one waited for the lock.
        if _fresh():
            return CLI
        build = subprocess.run(build_command(), capture_output=True, text=True)
    if build.returncode != 0 or not CLI.exists():
        pytest.fail("ProviderDataCli build failed:\n" + build.stdout[-3000:] + build.stderr[-2000:])
    return CLI


class _LazyCli(os.PathLike):
    """Stands in for the dll path in subprocess argument lists: resolving it builds (or skips) on first use."""

    def __fspath__(self) -> str:
        return str(ensure_cli())

    __str__ = __fspath__


LAZY_CLI = _LazyCli()


def run_json(command: str, specs) -> list:
    cli = ensure_cli()
    with tempfile.NamedTemporaryFile("w", suffix=".json", delete=False) as handle:
        json.dump(specs, handle)
    try:
        out = subprocess.run(["dotnet", str(cli), command, "--spec", handle.name], check=True, capture_output=True, text=True)
    finally:
        Path(handle.name).unlink()
    return json.loads(out.stdout)
