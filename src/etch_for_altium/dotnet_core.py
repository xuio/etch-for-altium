from __future__ import annotations

"""Thin process adapter to the shared .NET etch data plane; no domain logic."""

import json
import os
from pathlib import Path
import subprocess
from typing import Any


def provider_cli() -> Path:
    configured = os.environ.get("ETCH_PROVIDER_CLI")
    path = Path(configured) if configured else Path(__file__).resolve().parents[2] / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
    if not path.is_absolute() or not path.is_file():
        raise RuntimeError(f"shared .NET etch CLI not found: {path}")
    return path


def run_provider_cli(arguments: list[str], *, accepted_exit_codes: tuple[int, ...] = (0,)) -> dict[str, Any]:
    command = ["dotnet", str(provider_cli()), *arguments]
    result = subprocess.run(command, text=True, capture_output=True, check=False)
    if result.returncode not in accepted_exit_codes:
        message = result.stderr.strip() or result.stdout.strip() or f"exit {result.returncode}"
        raise RuntimeError(message)
    value = json.loads(result.stdout)
    if not isinstance(value, dict):
        raise RuntimeError("shared .NET etch CLI returned a non-object")
    return value


def project_status(input_path: str | Path, output_path: str | Path | None = None, *, cached_only: bool = False) -> dict[str, Any]:
    arguments = ["status", "--input", str(Path(input_path))]
    if output_path is not None:
        arguments += ["--output", str(Path(output_path))]
    arguments += ["--cached-only", str(cached_only).lower()]
    return run_provider_cli(arguments, accepted_exit_codes=(0, 4))


def verify_project_status(report_path: str | Path) -> dict[str, Any]:
    return run_provider_cli(["status-verify", "--input", str(Path(report_path))])
