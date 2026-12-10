"""etch API stubs, family library (34 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# dblib.create.apply  effect=write-design
def dblib_create_apply(
    *,
    db_path: str,
    if_hash: str,
    name: str,
    out_dir: str,
    mode: str = ...,
    records: list[Any] = ...,
    table: str = ...,
) -> dict[str, Any]:
    """Create a NEW local database library (.DbLib) through the public SDK: ACE OLEDB 16.0 connection to an existing Access..."""


# dblib.inspect  effect=read
def dblib_inspect(*, path: str, count_components: Any = ...) -> dict[str, Any]:
    """Read a local database library (.DbLib) through the public SDK: redacted connection string, tables (enabled, key..."""


# ipc_footprint.batch  effect=write-design
def ipc_footprint_batch(
    *,
    output_directory: str,
    generate_report: bool = True,
    input_files: list[Any] = ...,
    no_3d_model: bool = False,
    output_mode: str = "per-input-file",
    probe_only: bool = True,
    produce_step_model: Any = ...,
    strategy: str = "auto",
    timeout_seconds: int = 900,
) -> dict[str, Any]:
    """Generate validated PcbLibs through Altium's built-in native batch generator by default; the managed single-wizard..."""


# ipc_footprint.control_profile  effect=read
def ipc_footprint_control_profile() -> dict[str, Any]:
    """Validate and report the hot-reloaded Altium IPC batch-dialog control profile."""


# ipc_footprint.discover  effect=read
def ipc_footprint_discover() -> dict[str, Any]:
    """Inspect the installed IPC Footprint Generator server and registered commands."""


# ipc_footprint.finalize_focused  effect=write-design
def ipc_footprint_finalize_focused(*, output_path: str = ...) -> dict[str, Any]:
    """Save and typed-read back the focused generated PcbLib through IPCB_Library."""


# ipc_footprint.launcher_probe  effect=read
def ipc_footprint_launcher_probe() -> dict[str, Any]:
    """Inspect typed Altium launcher state for the IPC batch command."""


# ipc_footprint.options  effect=read
def ipc_footprint_options() -> dict[str, Any]:
    """List all installed Altium IPC batch-template families, single-wizard fallback coverage, density mappings, report..."""


# ipc_footprint.single_probe  effect=write-host
def ipc_footprint_single_probe(
    *,
    advance_to_finish: bool = False,
    expand_density: bool = False,
    package_type: str = ...,
    press_finish: bool = False,
    target_page: int = -1,
    timeout_seconds: int = 10,
) -> dict[str, Any]:
    """Launch and inventory the SDK IPC single-footprint wizard contract."""


# ipc_footprint.status  effect=read
def ipc_footprint_status(*, session_id: str = ...) -> dict[str, Any]:
    """Read an asynchronous IPC batch dialog session result."""


# library.apply  effect=write-design
def library_apply(
    *,
    allow_delete: bool = False,
    expected_sha256: str = ...,
    operations: list[Any] = ...,
    path: str = ...,
) -> dict[str, Any]:
    """Backup-first managed PcbLib/SchLib create/update/delete with exact primitive-property guards, safe-save..."""


# library.cmplib.create.apply  effect=write-design
def library_cmplib_create_apply(
    *,
    name: str,
    out_dir: str,
    components: list[Any] = ...,
    if_absent: bool = ...,
) -> dict[str, Any]:
    """Refuses (no save w/o Workspace); plan in error details"""


# library.cmplib.inspect  effect=read
def library_cmplib_inspect(*, path: str, if_hash: str = ..., max_components: int = ...) -> dict[str, Any]:
    """Read a local component library (.CmpLib) through the public SDK on a detached component set: groups, component..."""


# library.component_report  effect=read
def library_component_report(*, path: str, if_hash: str = ..., lib_type: str = ..., mode: str = ...) -> dict[str, Any]:
    """Probe-only library component report info on a candidate .SchLib/.PcbLib/.LibPkg copy (.IntLib refused..."""


# library.component_rule_check  effect=read
def library_component_rule_check(*, path: str, mode: str = ...) -> dict[str, Any]:
    """Run Altium's native file-library Component Rule Check; on a saved candidate SchLib/PcbLib, require the documented..."""


# library.initialize  effect=write-design
def library_initialize(*, path: str, overwrite: bool = False, template_path: str = ...) -> dict[str, Any]:
    """Create a clean SchLib (Altium OpenNewDocument, or a template) or PcbLib (from an allowlisted native template) with..."""


# library.inspect  effect=read
def library_inspect(
    *,
    artifact_path: str = ...,
    component: str = ...,
    footprint: str = ...,
    include_primitives: bool = False,
    page_limit: int = ...,
    page_offset: int = 0,
    path: str = ...,
) -> dict[str, Any]:
    """Extract promoted SchLib/PcbLib object summaries through managed typed APIs."""


# library.make_from_board  effect=write-design
def library_make_from_board(*, path: str, mode: str = ..., overwrite: bool = False) -> dict[str, Any]:
    """Run Altium's native Make PCB Library (PCB:BuildPCBLibrary) on a saved candidate board and save the new PcbLib to an..."""


# library.model.normalize  effect=read
def library_model_normalize(*, output_directory: str, path: str) -> dict[str, Any]:
    """Let Altium import a vendor STEP into a detached component body and write it back out until its STEP identity is..."""


# library.model_transform.apply  effect=write-design, restricted
def library_model_transform_apply(
    *,
    expected_sha256: str,
    path: str,
    items: list[Any] = ...,
    preview_id: str = ...,
    preview_receipt_path: str = ...,
) -> dict[str, Any]:
    """Apply one previewed transform to the source PcbLib: stamped preview receipt on the exact source bytes, backup-first..."""


# library.model_transform.board_export_probe  effect=read
def library_model_transform_board_export_probe(
    *,
    board_expected_sha256: str,
    board_path: str,
    expected_sha256: str,
    outjob_expected_sha256: str,
    outjob_path: str,
    output_path: str,
    path: str,
    artifact_path: str = ...,
    body_unique_id: str = ...,
    clear_existing_board: bool = False,
    component: str = ...,
    component_placement: Any = ...,
    desired_transform: Any = ...,
    expected_current_transform: Any = ...,
    ipc2581_output_directory: str = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Board-staged model export probe: Stage one exact footprint in an empty disposable PcbDoc; export it through the..."""


# library.model_transform.export_probe  effect=read
def library_model_transform_export_probe(
    *,
    body_unique_id: str,
    component: str,
    expected_sha256: str,
    output_path: str,
    path: str,
    artifact_path: str = ...,
    expected_current_transform: Any = ...,
    mode: str = ...,
) -> dict[str, Any]:
    """Model export route probe: Probe build-scoped native model export routes against one exact stored transform without..."""


# library.model_transform.inspect  effect=read
def library_model_transform_inspect(
    *,
    path: str,
    artifact_path: str = ...,
    components: list[str] = ...,
    disable_raw_step_cache: bool = False,
    export_models: bool = ...,
    include_pads: bool = True,
    output_directory: str = ...,
) -> dict[str, Any]:
    """Inspect complete native PcbLib STEP transforms, pad/mechanical anchors and optionally export embedded models; step..."""


# library.model_transform.preview  effect=read
def library_model_transform_preview(
    *,
    component: str,
    expected_sha256: str,
    output_directory: str,
    path: str,
    transforms: list[Any],
    body_unique_id: str = ...,
    freeze_screen: bool = True,
    height: int = 1000,
    seat: str = ...,
    views: list[str] = ...,
    width: int = 1600,
    zooms: list[Any] = ...,
) -> dict[str, Any]:
    """Write 1..24 candidate model transforms onto a disposable PcbLib copy; render each with native top/front/right views..."""


# library.package.compile  effect=write-design
def library_package_compile(*, output_path: str, project_path: str = ...) -> dict[str, Any]:
    """Compile an exact LibPkg and require a fresh hashed IntLib output."""


# library.pad_mask.probe  effect=read
def library_pad_mask_probe(*, source_path: str = ...) -> dict[str, Any]:
    """Probe factory, ownership, cache and replication behavior for exact native pad mask-mode round trips without saving..."""


# library.report  effect=write-artifact
def library_report(
    *,
    path: str,
    mode: str = ...,
    output_path: str = ...,
    overwrite: bool = False,
    style: str = ...,
) -> dict[str, Any]:
    """Run Altium's native library report (Sch:/PCB:GenerateLibraryReport) on a saved candidate SchLib/PcbLib: style..."""


# library.schema.apply  effect=write-design
def library_schema_apply(
    *,
    destination_path: str,
    expected_plan_hash: str,
    expected_source_sha256: str,
    source_path: str,
    expected_destination_sha256: str = ...,
    expected_receipt_sha256: str = ...,
    receipt_path: str = ...,
    target_version: str = ...,
) -> dict[str, Any]:
    """Atomically publish a hash-bound library IR migration with rollback and target-schema readback."""


# library.schema.plan  effect=read
def library_schema_plan(
    *,
    source_path: str,
    expected_plan_output_sha256: str = ...,
    plan_path: str = ...,
    target_version: str = ...,
) -> dict[str, Any]:
    """Plan an explicit lossless versioned symbol/component/release IR migration."""


# library.template.apply  effect=write-design
def library_template_apply(
    *,
    expected_plan_hash: str,
    instance_path: str,
    output_path: str,
    expected_output_sha256: str = ...,
) -> dict[str, Any]:
    """Atomically publish a planned canonical Component IR manifest with stale-state guards, backup, rollback and readback."""


# library.template.plan  effect=read
def library_template_plan(*, instance_path: str, observed_path: str = ...) -> dict[str, Any]:
    """Resolve a component template into canonical Component IR and produce a hash-bound create/update/no-op plan."""


# library.template.validate  effect=read
def library_template_validate(*, path: str) -> dict[str, Any]:
    """Validate hash-pinned, inheritable local component templates and typed parameter policies."""


# library.transfer.apply  effect=write-design
def library_transfer_apply(
    *,
    components: list[Any],
    destination_path: str,
    expected_destination_sha256: str,
    expected_source_sha256: str,
    source_path: str,
    collision_policy: str = ...,
) -> dict[str, Any]:
    """Clone selected complete native symbols or footprints into another library, preserving unselected components and..."""


# library.transfer.plan  effect=read
def library_transfer_plan(
    *,
    components: list[Any],
    destination_path: str,
    expected_destination_sha256: str,
    expected_source_sha256: str,
    source_path: str,
    collision_policy: str = ...,
) -> dict[str, Any]:
    """Plan hash-bound whole-symbol or whole-footprint transfer between same-kind native libraries with collision detection..."""
