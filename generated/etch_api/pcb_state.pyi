"""etch API stubs, family pcb_state (28 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# design.check  effect=read
def design_check(
    *,
    pcb_path: str,
    project_path: str,
    report_path: str,
    drc_report_path: str = ...,
    eco_report_path: str = ...,
    mba_bundle_path: str = ...,
    mba_path: str = ...,
    pcb_bundle_paths: list[str] = ...,
    run_drc: bool = True,
    run_eco: bool = True,
    run_mba_validation: bool = True,
) -> dict[str, Any]:
    """Compile and hash-bind project checks: native project status, schematic-to-PCB ECO drift, PCB DRC, PcbDoc-to-MbaDoc..."""


# design.cross_probe.inspect  effect=read
def design_cross_probe_inspect(
    *,
    difference_id: str,
    pcb_path: str,
    project_path: str,
    sync_artifact_path: str,
    artifact_path: str = ...,
    capture_directory: str = ...,
    height: int = 1000,
    width: int = 1600,
) -> dict[str, Any]:
    """Resolve one hash-bound native sync difference to exact live schematic and PCB stable identities without mutation or..."""


# design.mba.pull  effect=read
def design_mba_pull(
    *,
    bindings_path: str,
    output_directory: str,
    path: str,
    force_refresh: bool = False,
    snapshot_path: str = ...,
) -> dict[str, Any]:
    """Pull a saved native MbaDoc into a verified IR-v2 Merkle mirror with hash-bound child board manifests and project..."""


# design.pad_ownership.probe  effect=read
def design_pad_ownership_probe(*, component_designator: str, pcb_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Run the provider-bound, read-only pad ownership acquisition/filter/handle/process matrix without coordinates or file..."""


# design.pcb.apply  effect=write-design
def design_pcb_apply(
    *,
    approval_ledger_path: str = ...,
    approval_path: str = ...,
    approval_request_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    desired_bundle_path: str = ...,
    expected_plan_hash: str = ...,
    import_state: bool = False,
    journal_path: str = ...,
    migration_registry_fingerprint: str = ...,
    observed_bundle_path: str = ...,
    path: str = ...,
    plan_id: str = ...,
    plan_path: str = ...,
    receipt_path: str = ...,
    state_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Apply an exact approved board-state plan: stackup, rules, classes, endpoint-identified From-To/xSignal intent..."""


# design.pcb.census  effect=read
def design_pcb_census(
    *,
    path: str,
    artifact_path: str = ...,
    property_sample_limit: int = 1,
    sample_limit: int = 24,
) -> dict[str, Any]:
    """Single-pass read-only native PcbDoc object/property, identity, layer and route-ownership census for IR-v2 coverage..."""


# design.pcb.copper.apply  effect=write-design
def design_pcb_copper_apply(
    *,
    expected_sha256: str,
    path: str,
    drc: bool = True,
    drc_accepted: list[Any] = ...,
    drc_allowed_new: int = 0,
    drc_mode: str = ...,
    fault_after: str = ...,
    grid_nm: int = 10,
    nets: list[Any] = ...,
    plan_hash: str = ...,
    preflight: bool = False,
    restore_sha256: str = ...,
    rollback_backup: str = ...,
) -> dict[str, Any]:
    """Apply a copper IR plan: the host checks plan_hash and a fresh scoped re-pull first; delete the board copper each..."""


# design.pcb.plan  effect=read
def design_pcb_plan(
    *,
    desired_bundle_path: str,
    migration_registry_fingerprint: str,
    observed_bundle_path: str,
    path: str,
    approval_ledger_path: str = ...,
    approval_request_path: str = ...,
    artifact_path: str = ...,
    import_state: bool = False,
    plan_path: str = ...,
    state_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Build a loss-gated IR-v2 PcbDoc plan; exact approval tuples for promoted stackup, plane assignment, durable typed..."""


# design.pcb.pull  effect=read
def design_pcb_pull(
    *,
    output_directory: str,
    path: str,
    force_refresh: bool = False,
    identity_seed_bundle_path: str = ...,
    policy_hash: str = ...,
    select: list[str] = ...,
    snapshot_path: str = ...,
) -> dict[str, Any]:
    """Pull a saved native PcbDoc into a verified IR-v2 Merkle mirror; one serial iterator, stable correlation, split/merge..."""


# design.pin_swap_option.set  effect=write-design
def design_pin_swap_option_set(
    *,
    checked: bool,
    pcb_path: str,
    artifact_path: str = ...,
    component_designators: list[str] = ...,
    pad_swap_ids: list[Any] = ...,
    plan_only: bool = False,
    preference_dialog_phase: Any = ...,
    preference_dialog_probe: bool = False,
    preference_result_path: str = ...,
    project_path: str = ...,
    source_unique_ids: list[str] = ...,
) -> dict[str, Any]:
    """Set the PCB-specific native EnablePinSwapping state on selected disposable-candidate components and prove it through..."""


# design.swap_optimizer.probe  effect=read
def design_swap_optimizer_probe(*, pcb_path: str, project_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Native pin/net optimizer probe: Fingerprint the installed native automatic net/pin optimizer surface and fail closed..."""


# design.swap_optimizer.run  effect=write-design
def design_swap_optimizer_run(
    *,
    journal_path: str,
    pcb_path: str,
    project_path: str,
    receipt_path: str,
    artifact_path: str = ...,
    discovery_only: bool = False,
    iterative: bool = False,
    scope: Any = ...,
) -> dict[str, Any]:
    """Run the zero-parameter native optimizer only as a candidate rollback probe; exact scope and swap-pair enumeration..."""


# design.sync.check  effect=read
def design_sync_check(
    *,
    artifact_path: str,
    expected_pcb_sha256: str,
    expected_project_sha256: str,
    pcb_path: str,
    project_path: str,
    report_path: str,
    cache_directory: str = ...,
    force_cold_compare: bool = False,
) -> dict[str, Any]:
    """Compile and inspect SCH-to-PCB synchronization; through Altium's compare-only typed difference manager, returning..."""


# pcb.component_primitives.inspect  effect=read
def pcb_component_primitives_inspect(
    *,
    designators: list[Any],
    path: str,
    artifact_path: str = ...,
    model_output_directory: str = ...,
) -> dict[str, Any]:
    """Footprint primitive state: Inspect the full native pad, mask, paste, body and other primitive state of selected..."""


# pcb.components.inspect  effect=read
def pcb_components_inspect(*, path: str, artifact_path: str = ..., designators: list[Any] = ...) -> dict[str, Any]:
    """Inspect exact native component XY, microdegree rotation, side, lock, stable source correlation and containing-room..."""


# pcb.components.rotation.apply  effect=write-design
def pcb_components_rotation_apply(
    *,
    expected_sha256: str,
    path: str,
    plan: dict[str, Any],
    drc: bool = True,
) -> dict[str, Any]:
    """Apply a pcb.components.rotation.plan exactly: rotate the parts in one native transaction, safe-save, reopen and..."""


# pcb.components.rotation.plan  effect=read
def pcb_components_rotation_plan(
    *,
    path: str,
    designators: list[str] = ...,
    objective: str = ...,
    selection: bool = False,
    steps: int = ...,
) -> dict[str, Any]:
    """Optimize Selected Rotations: read-only hash-bound plan turning named or selected parts (steps 90 or 45 degrees) to..."""


# pcb.components.validate_placement  effect=write-design
def pcb_components_validate_placement(
    *,
    capture_output_directory: str,
    drc_report_path: str,
    path: str,
    artifact_path: str = ...,
    designators: list[Any] = ...,
    height: int = 1000,
    views: list[Any] = ...,
    width: int = 1600,
) -> dict[str, Any]:
    """Gate declared component placement with exact native readback, native DRC and forced fresh selected-component..."""


# pcb.copper.inspect  effect=read
def pcb_copper_inspect(
    *,
    path: str,
    artifact_path: str = ...,
    designators: Any = ...,
    frame: Any = ...,
    include: list[str] = ...,
    layers: Any = ...,
    limit: int = ...,
    max_contour_points: Any = ...,
    nets: Any = ...,
    region_mm: Any = ...,
    simplify_mm: Any = ...,
) -> dict[str, Any]:
    """Read-only bulk copper geometry in mm (frame board = from the board origin, default; absolute = native PCB..."""


# pcb.groups.apply  effect=write-design
def pcb_groups_apply(
    *,
    expected_sha256: str,
    path: str,
    plan: dict[str, Any],
    designators: Literal["auto", "keep"] = "auto",
    drc: bool = True,
) -> dict[str, Any]:
    """Apply a pcb.groups.plan exactly: component poses (and optional component classes/rooms) in one native transaction..."""


# pcb.groups.derive  effect=read
def pcb_groups_derive(
    *,
    path: str,
    artifact_path: str = ...,
    connectors: Any = ...,
    courtyard_layers: list[str] = ...,
    courtyard_margin_mm: float = 0.25,
    ground_nets: Any = ...,
    power_nets: Any = ...,
) -> dict[str, Any]:
    """Read-only component pre-grouping from the board netlist and component classes: anchor ICs and connectors with the..."""


# pcb.groups.move  effect=write-design
def pcb_groups_move(
    *,
    designators: list[str],
    expected_sha256: str,
    path: str,
    allow_locked: bool = False,
    delta_nm: list[Any] = ...,
    drc: bool = True,
) -> dict[str, Any]:
    """Translate named components rigidly by a delta (a normal move of a selection, e.g"""


# pcb.groups.plan  effect=read
def pcb_groups_plan(
    *,
    groups: list[Any],
    path: str,
    rectangle_nm: list[Any],
    allow_locked: bool = False,
    artifact_path: str = ...,
    component_class: bool = False,
    courtyard_layers: list[str] = ...,
    courtyard_margin_mm: float = 0.25,
    gap_mm: float = 0.2,
    grid_mm: float = 0.05,
    group_gap_mm: float = 2,
    room: bool = False,
) -> dict[str, Any]:
    """Read-only hash-bound placement of accepted groups: each satellite beside the anchor pin it serves (two-pin parts..."""


# pcb.jumpers.apply  effect=write-design
def pcb_jumpers_apply(
    *,
    designator: str,
    if_hash: str,
    path: str,
    assignments: list[Any] = ...,
    out_dir: str = ...,
    set_kind: str = ...,
) -> dict[str, Any]:
    """Set pad JumperIDs on a placed part (optional kind Jumper); hash guard, save/reopen readback, byte-exact rollback."""


# pcb.jumpers.inspect  effect=read
def pcb_jumpers_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Read net jumpers, JumperID pad groups and net subnets."""


# pcb.placement.plan  effect=read
def pcb_placement_plan(
    *,
    path: str,
    artifact_path: str = ...,
    connector_edge_offset_mm: float = 0,
    connector_placement: str = ...,
    connectors: list[str] = ...,
    courtyard_layers: list[str] = ...,
    courtyard_margin_mm: float = 0.25,
    designators: list[str] = ...,
    gap_mm: float = 0,
    grid_mm: float = 0.5,
    mode: str = "planner",
    rectangle_nm: list[Any] = ...,
    room: str = ...,
    rotations: str = "any",
) -> dict[str, Any]:
    """Read-only deterministic placement proposal for named components or a room's members inside the room or a rectangle..."""


# pcb.rooms.inspect  effect=read
def pcb_rooms_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect first-class native confinement rooms: identity, exact stored shape, layer, lock, membership scope and..."""


# project.review  effect=read
def project_review(
    *,
    design_report_path: str,
    drc_report_path: str,
    pcb_path: str,
    project_path: str,
    report_path: str,
    review_html_path: str,
    review_queue_path: str,
    semantic_artifact_path: str,
    sync_artifact_path: str,
    sync_report_path: str,
    visual_directory: str,
    visual_manifest_path: str,
    artifact_store_directory: str = ...,
    baseline_ms: int = 0,
    baseline_receipt_hash: str = ...,
    expected_document_count: Any = ...,
    force: bool = True,
    height: int = 900,
    performance_classification: str = ...,
    retain_document_path: str = ...,
    views: Any = ...,
    width: int = 1280,
) -> dict[str, Any]:
    """Resolve and compile one project exactly once; then reuse the same compiled snapshot for Messages, stable..."""
