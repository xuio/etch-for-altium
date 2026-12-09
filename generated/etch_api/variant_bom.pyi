"""etch API stubs, family variant_bom (16 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# bom.activebom.apply  effect=write-design
def bom_activebom_apply(
    *,
    expected_bom_sha256: str,
    expected_plan_hash: str,
    bom_path: str = ...,
    desired: dict[str, Any] = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Apply an ActiveBOM plan through the typed SDK BOM manager with backup, save, reopen readback and rollback."""


# bom.activebom.inspect  effect=read
def bom_activebom_inspect(*, bom_path: str, export_csv_path: str = ..., project_path: str = ...) -> dict[str, Any]:
    """Read an ActiveBOM document: line items, custom columns and values, line numbers, part choices and options; no..."""


# bom.activebom.plan  effect=read
def bom_activebom_plan(
    *,
    expected_bom_sha256: str,
    bom_path: str = ...,
    desired: dict[str, Any] = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Plan hash-bound ActiveBOM custom columns, per-line custom column values and line numbers from a desired state."""


# bom.apply  effect=write-design
def bom_apply(
    *,
    expected_plan_hash: str,
    expected_project_sha256: str,
    bulk: Any = ...,
    full: bool = False,
    project_path: str = ...,
    updates: list[Any] = ...,
    variant_name: str = ...,
    variant_updates: list[Any] = ...,
) -> dict[str, Any]:
    """Apply a hash-bound bom.plan of source component parameters (unchanged-detect, only changed sheets saved..."""


# bom.diff  effect=read
def bom_diff(*, after_path: str = ..., artifact_path: str = ..., before_path: str = ...) -> dict[str, Any]:
    """Compare canonical BOM artifacts by stable designator identity."""


# bom.export  effect=read
def bom_export(
    *,
    project_path: str,
    format: str = ...,
    grouped: bool = True,
    include_parameters: bool = True,
    jlc: bool = False,
    outjob_path: str = ...,
    output_directory: str = ...,
    output_kind: str = ...,
    output_medium: str = ...,
    output_path: str = ...,
    variant_name: str = ...,
) -> dict[str, Any]:
    """Export canonical JSON/CSV or JLC-compatible CSV; native XLSX/PDF are delegated to OutJobs."""


# bom.inspect  effect=read
def bom_inspect(
    *,
    artifact_path: str = ...,
    grouped: bool = False,
    include_parameters: bool = True,
    project_path: str = ...,
    variant_name: str = ...,
) -> dict[str, Any]:
    """Inspect a canonical component/group BOM from compiled native parts, parameters and project variants."""


# bom.plan  effect=read
def bom_plan(
    *,
    expected_project_sha256: str,
    bulk: Any = ...,
    full: bool = False,
    project_path: str = ...,
    updates: list[Any] = ...,
    variant_name: str = ...,
    variant_updates: list[Any] = ...,
) -> dict[str, Any]:
    """Plan hash-bound source component parameter and variant edits without mutating derived BOM fields; bulk rules match..."""


# bom.validate  effect=read
def bom_validate(
    *,
    bom_path: str,
    artifact_path: str = ...,
    column_map: dict[str, Any] = ...,
    project_path: str = ...,
    require_footprint: bool = True,
    require_library_identity: bool = True,
    variant_name: str = ...,
) -> dict[str, Any]:
    """Compile and reconcile BOM designators, fitted state, library identities and footprints against native logical parts..."""


# design.variant.apply  effect=write-design
def design_variant_apply(
    *,
    approval_ledger_path: str,
    approval_path: str = ...,
    approval_request_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    desired_bundle_path: str = ...,
    expected_plan_hash: str = ...,
    journal_path: str = ...,
    observed_bundle_path: str = ...,
    plan_id: str = ...,
    plan_path: str = ...,
    project_path: str = ...,
    receipt_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Apply an approved project-variant plan through backup-first save/reopen/compile/pull convergence and byte-exact rollback"""


# design.variant.delete  effect=destructive
def design_variant_delete(
    *,
    approval_ledger_path: str,
    approval_request_path: str,
    expected_plan_hash: str,
    expected_project_sha256: str,
    plan_path: str,
    project_path: str,
    variant_uid: str,
    approval_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    navigation_right_keys: int = ...,
) -> dict[str, Any]:
    """Delete one project variant by explicit native UID; only under an approved design.variant.delete_plan that still..."""


# design.variant.delete_plan  effect=read
def design_variant_delete_plan(
    *,
    expected_project_sha256: str,
    plan_path: str,
    project_path: str,
    variant_uid: str,
    approval_ledger_path: str = ...,
    approval_request_path: str = ...,
    approval_subject_path: str = ...,
    artifact_path: str = ...,
) -> dict[str, Any]:
    """Read-only: run every variant-delete guard against the compiled native census and write a hash-bound electrical-risk..."""


# design.variant.plan  effect=read
def design_variant_plan(
    *,
    desired_bundle_path: str,
    observed_bundle_path: str,
    project_path: str,
    approval_ledger_path: str = ...,
    approval_request_path: str = ...,
    approval_subject_path: str = ...,
    artifact_path: str = ...,
    plan_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Build an Altium-free electrical-risk variant plan with exact content-bound approval tuples"""


# design.variant.pull  effect=read
def design_variant_pull(
    *,
    output_directory: str,
    force_refresh: bool = False,
    policy_hash: str = ...,
    project_path: str = ...,
    snapshot_path: str = ...,
) -> dict[str, Any]:
    """Pull compiled native project variants and stable component-correlated variation state into strict IR-v2 with..."""


# design.variant.query  effect=read
def design_variant_query(
    *,
    manifest_path: str,
    object_root: str,
    artifact_path: str = ...,
    variant_names: list[str] = ...,
) -> dict[str, Any]:
    """Query fitted/DNP, alternate-part and parameter differences from a verified variant bundle without touching Altium."""


# variant.inspect  effect=read
def variant_inspect(*, project_path: str = ...) -> dict[str, Any]:
    """Inspect variants and component variations."""
