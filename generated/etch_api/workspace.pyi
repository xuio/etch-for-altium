"""etch API stubs, family workspace (16 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# altium.selection.get  effect=read
def altium_selection_get(*, page: int = 0, page_size: int = 200, snapshot_id: str = ...) -> dict[str, Any]:
    """Passive immutable snapshot of the operator's current selection; current view's PcbDoc/SchDoc, paged object records..."""


# altium.selection.validate  effect=read
def altium_selection_validate(*, objects: str = ..., snapshot_id: str = ...) -> dict[str, Any]:
    """Re-validate selection snapshot or object-record locators against open documents; 409 SELECTION_STALE with a..."""


# design.show  effect=write-host
def design_show(
    *,
    document_path: str,
    target: dict[str, Any],
    retain_document_path: str = ...,
    selection: str = ...,
) -> dict[str, Any]:
    """Select and frame one known PCB/schematic object, object record or pcb.drc row in the live editor without hiding..."""


# design.workspace.apply  effect=write-design
def design_workspace_apply(
    *,
    approval_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    desired_bundle_path: str = ...,
    expected_plan_hash: str = ...,
    journal_path: str = ...,
    observed_bundle_path: str = ...,
    path: str = ...,
    plan_id: str = ...,
    plan_path: str = ...,
    receipt_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Apply an approved candidate DsnWrk plan; native live-workspace import/export with byte-exact operator-state..."""


# design.workspace.plan  effect=read
def design_workspace_plan(
    *,
    desired_bundle_path: str,
    observed_bundle_path: str,
    path: str,
    artifact_path: str = ...,
    plan_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Create a hash-bound low-tier DsnWrk create/update plan with ordered members, promoted settings and exact native guards"""


# design.workspace.pull  effect=read
def design_workspace_pull(
    *,
    output_directory: str,
    path: str,
    force_refresh: bool = False,
    policy_hash: str = ...,
    snapshot_path: str = ...,
) -> dict[str, Any]:
    """Mirror a saved DsnWrk into strict IR-v2 with ordered member identity, file-backed settings, explicit loss and..."""


# design.workspace.query  effect=read
def design_workspace_query(*, manifest_path: str, objects_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Return ordered workspace members plus project and project-document hashes from a verified bundle without consulting..."""


# workspace.close_document  effect=write-host
def workspace_close_document(*, path: str = ...) -> dict[str, Any]:
    """Close one allowlisted document and verify it is evicted from the Altium client cache."""


# workspace.close_documents  effect=write-host
def workspace_close_documents(
    *,
    force_modified: bool = False,
    include_focused_document: bool = ...,
    include_loaded_project_documents: bool = ...,
    paths: list[Any] = ...,
) -> dict[str, Any]:
    """Close allowlisted stale or loaded project documents in one native call while preserving modified documents by default."""


# workspace.close_project  effect=write-host
def workspace_close_project(*, path: str, project_handle: str = ..., project_path: str = ...) -> dict[str, Any]:
    """Close an explicit project (path, alias project_path, or project_handle from workspace.inspect for a project outside..."""


# workspace.inspect  effect=read
def workspace_inspect() -> dict[str, Any]:
    """Focused project and document inventory."""


# workspace.open_project  effect=write-host
def workspace_open_project(*, project_path: str, compile: bool = True) -> dict[str, Any]:
    """Open a project the way an operator does (shown, schematic and PCB documents loaded, optionally compiled) and keep it..."""


# workspace.project_group.export  effect=write-design
def workspace_project_group_export(*, if_hash: str = ..., out_path: str = ...) -> dict[str, Any]:
    """Save the current project group to a new .DsnWrk (or in place with if_hash) natively, reopen and read back path and..."""


# workspace.project_group.import  effect=write-host
def workspace_project_group_import(*, path: str = ...) -> dict[str, Any]:
    """Open a saved project group (.DsnWrk) as the current workspace natively; refuses unsaved changes; reads back path and..."""


# workspace.save_manually_edited_sheet  effect=write-design
def workspace_save_manually_edited_sheet(*, expected_disk_sha256: str, path: str) -> dict[str, Any]:
    """Save an operator-edited sheet: One-time candidate-only native save of the operator-edited Top or Digital sheet with..."""


# workspace.show_document  effect=write-host
def workspace_show_document(*, path: str, kind: str = ...) -> dict[str, Any]:
    """Explicitly show and focus one allowlisted document for operator visibility; never a state-critical precondition."""
