"""etch API stubs, family schematic_state (4 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# schematic.check  effect=write-host
def schematic_check(
    *,
    index_path: str,
    path: str,
    artifact_path: str = ...,
    capture_directory: str = ...,
    close_project_after: bool = False,
    contract_path: str = ...,
    report_path: str = ...,
    retain_documents_after: bool = False,
) -> dict[str, Any]:
    """Native ERC: hash-bind project and sheet bundles, compile, resolve Messages, join UniqueIDs to IR addresses..."""


# schematic.project.refresh  effect=write-host
def schematic_project_refresh(
    *,
    path: str,
    artifact_path: str = ...,
    bundle_directory: str = ...,
    capture_directory: str = ...,
    force_refresh: bool = False,
    index_path: str = ...,
    require_complete: bool = False,
    retain_documents_through_capture: bool = True,
) -> dict[str, Any]:
    """Export one schematic-bundle per project SchDoc plus a project index, and capture changed-sheet native painter output..."""


# schematic.refresh  effect=write-host
def schematic_refresh(
    *,
    artifact_path: str = ...,
    bundle_path: str = ...,
    capture: bool = True,
    capture_directory: str = ...,
    force_refresh: bool = False,
    path: str = ...,
    require_complete: bool = False,
) -> dict[str, Any]:
    """Export a lossless SchDoc observe bundle with fail-closed loss report and observe ownership."""


# schematic.state.plan  effect=read
def schematic_state_plan(
    *,
    desired_bundle_path: str,
    artifact_path: str = ...,
    observed_bundle_path: str = ...,
    path: str = ...,
    plan_path: str = ...,
) -> dict[str, Any]:
    """Host-side observe-ownership plan against schematic bundles; no Altium object-model access."""
