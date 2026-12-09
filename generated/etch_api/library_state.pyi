"""etch API stubs, family library_state (13 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# library.converge  effect=write-design, restricted
def library_converge(
    *,
    allow_delete: bool = False,
    approval_output_path: str = ...,
    approval_path: str = ...,
    approvals: Any = ...,
    approvals_path: str = ...,
    approve_electrical_risks: bool = False,
    artifact_path: str = ...,
    asset_directory: str = ...,
    attribution_ledger_path: str = ...,
    desired_bundle_path: str = ...,
    layer_profile: Any = ...,
    path: str = ...,
    plan_path: str = ...,
    prior_state_path: str = ...,
    receipt_path: str = ...,
    require_layer_profile: bool = False,
    state_path: str = ...,
    summary_path: str = ...,
) -> dict[str, Any]:
    """Autonomously refresh, lifecycle-plan, apply through the kind-specific transaction, reopen, re-export and require an..."""


# library.generator.capture  effect=read
def library_generator_capture(
    *,
    bundle_path: str,
    path: str,
    artifact_path: str = ...,
    asset_directory: str = ...,
    capability_fingerprint: str = ...,
    generator: str = "altium-native",
    inputs: Any = ...,
    layer_profile: Any = ...,
    require_layer_profile: bool = False,
) -> dict[str, Any]:
    """Capture a native generator result as a content-addressed baseline bundle with exact inputs and capability fingerprint."""


# library.import  effect=read
def library_import(
    *,
    adoption_report_path: str,
    desired_bundle_path: str,
    path: str,
    state_path: str,
    artifact_path: str = ...,
    asset_directory: str = ...,
    layer_profile: Any = ...,
    ownership: str = "imported",
    ownership_overrides: dict[str, Any] = ...,
    require_layer_profile: bool = False,
) -> dict[str, Any]:
    """Adopt a complete arbitrary native PcbLib or SchLib into desired and prior-state bundles with extracted assets..."""


# library.recover  effect=write-design
def library_recover(*, path: str, mode: str = "inspect") -> dict[str, Any]:
    """Inspect or roll back interrupted whole-library transactions using durable staging and backup journals."""


# library.refresh  effect=read
def library_refresh(
    *,
    path: str,
    allow_cache: bool = False,
    artifact_path: str = ...,
    asset_directory: str = ...,
    bundle_path: str = ...,
    disable_incremental_pull: bool = False,
    disable_raw_step_cache: bool = False,
    layer_profile: Any = ...,
    publication_library_key: str = ...,
    publication_registry_path: str = ...,
    recycle_after: bool = False,
    require_complete: bool = False,
    require_layer_profile: bool = False,
) -> dict[str, Any]:
    """Export a whole native PcbLib or SchLib to canonical exact library state with an explicit fail-closed loss report."""


# library.release.prepare  effect=write-design
def library_release_prepare(
    *,
    journal_path: str,
    artifact_path: str = ...,
    entries: list[Any] = ...,
    release_id: str = ...,
) -> dict[str, Any]:
    """Stage a byte-exact multi-library candidate set after native document preflight, without mutating release targets."""


# library.release.publish  effect=write-design, restricted
def library_release_publish(
    *,
    journal_path: str,
    artifact_path: str = ...,
    entries: list[Any] = ...,
    release_id: str = ...,
) -> dict[str, Any]:
    """Publish a preflighted multi-library candidate set with durable journal, exact hashes, per-target backups and..."""


# library.schdoc_symbols.inspect  effect=read
def library_schdoc_symbols_inspect(
    *,
    output_path: str,
    desired_bundle_path: str = ...,
    exclude_candidate_names: list[Any] = ...,
    library_name: str = "reference-schdoc-symbols",
    normalize_instances: bool = True,
    ownership: str = "managed",
    paths: list[Any] = ...,
) -> dict[str, Any]:
    """Read hash-preserved SchDoc byte copies natively and export each distinct embedded symbol instance through the same..."""


# library.state.apply  effect=write-design
def library_state_apply(
    *,
    allow_delete: bool = False,
    approval_output_path: str = ...,
    approval_path: str = ...,
    approvals: Any = ...,
    approvals_path: str = ...,
    approve_electrical_risks: bool = False,
    artifact_path: str = ...,
    asset_directory: str = ...,
    attribution_ledger_path: str = ...,
    desired_bundle_path: str = ...,
    layer_profile: Any = ...,
    path: str = ...,
    plan_id: str = ...,
    plan_path: str = ...,
    prior_state_path: str = ...,
    receipt_path: str = ...,
    require_layer_profile: bool = False,
    state_path: str = ...,
    strict: bool = False,
    summary_path: str = ...,
) -> dict[str, Any]:
    """Apply a reviewed lifecycle-aware plan through the kind-specific backup-first transaction, preserve ignored state..."""


# library.state.canonicalize  effect=read
def library_state_canonicalize(*, input_path: str, output_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Canonicalize and hash a provider JSON document; the plugin's exact normalization contract, without opening a..."""


# library.state.lock.inspect  effect=read
def library_state_lock_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect the durable metadata and live OS-handle status of a provider library lock."""


# library.state.plan  effect=write-host
def library_state_plan(
    *,
    desired_bundle_path: str,
    allow_delete: bool = False,
    approval_output_path: str = ...,
    approvals: Any = ...,
    approvals_path: str = ...,
    artifact_path: str = ...,
    asset_directory: str = ...,
    layer_profile: Any = ...,
    path: str = ...,
    plan_path: str = ...,
    prior_state_path: str = ...,
    require_layer_profile: bool = False,
    response_mode: str = "full",
    strict: bool = False,
    summary_path: str = ...,
) -> dict[str, Any]:
    """Refresh native library state; create an immutable whole-library semantic plan with prevent_destroy, ignore_changes..."""


# library.state.review  effect=write-host
def library_state_review(
    *,
    desired_bundle_path: str,
    output_directory: str,
    path: str,
    plan_path: str,
    review_path: str,
    allow_delete: bool = False,
    approvals: Any = ...,
    artifact_path: str = ...,
    asset_directory: str = ...,
    force: bool = ...,
    formats: list[str] = ...,
    height: int = ...,
    layer_profile: Any = ...,
    layers: Any = ...,
    prior_state_path: str = ...,
    require_layer_profile: bool = False,
    views: Any = ...,
    width: int = ...,
) -> dict[str, Any]:
    """Stale-check a saved plan against fresh native state; render only its affected existing resources, with exact..."""
