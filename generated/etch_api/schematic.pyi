"""etch API stubs, family schematic (58 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# design.annotation_swap.apply  effect=write-design
def design_annotation_swap_apply(
    *,
    expected_plan_hash: str,
    journal_path: str,
    pcb_path: str,
    plan_path: str,
    project_path: str,
    receipt_path: str,
    sync_artifact_path: str,
    sync_report_path: str,
    approval_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    drc_report_path: str = ...,
    save_route: str = ...,
) -> dict[str, Any]:
    """Apply declared annotation moves through Altium's native engines"""


# design.annotation_swap.inspect  effect=read
def design_annotation_swap_inspect(*, pcb_path: str, project_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Mirror compiled annotation state plus native pin/part/gate swap eligibility without mutation."""


# design.annotation_swap.plan  effect=read
def design_annotation_swap_plan(
    *,
    expected_pcb_sha256: str,
    expected_project_sha256: str,
    pcb_path: str,
    plan_path: str,
    project_path: str,
    artifact_path: str = ...,
    expected_netlist_delta: list[Any] = ...,
    operations: list[Any] = ...,
    schematic_update_method: str = ...,
    sync_preflight: str = ...,
) -> dict[str, Any]:
    """Persist an ELEVATED hash-bound plan containing only caller-declared annotation moves, exact swap pin pairs and the..."""


# design.annotation_swap.trial  effect=write-design
def design_annotation_swap_trial(
    *,
    expected_plan_hash: str,
    pcb_path: str,
    plan_path: str,
    project_path: str,
    artifact_path: str = ...,
) -> dict[str, Any]:
    """Try an unblocked hash-bound native-normalize pin-swap plan in memory: native NormalizePinSwaps/ExecuteChanges..."""


# fpga.pins.compare  effect=read
def fpga_pins_compare(
    *,
    constraint_path: str,
    designator: str,
    artifact_path: str = ...,
    compile: bool = True,
    format: str = ...,
    net_map: dict[str, Any] = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Compare a vendor FPGA pin-constraint file (XDC, PDC, CST, LPF) with the FPGA part's pins and nets in the compiled..."""


# logical.connectivity.apply  effect=write-design
def logical_connectivity_apply(
    *,
    expected_desired_hash: str,
    expected_project_options_hash: str,
    project_path: str,
    approvals: Any = ...,
    desired: dict[str, Any] = ...,
    desired_path: str = ...,
    placement: dict[str, Any] = ...,
    placement_path: str = ...,
) -> dict[str, Any]:
    """Materialize approved logical intent as native ports, sheet entries, harnesses and derived wires, then compile."""


# logical.connectivity.plan  effect=read
def logical_connectivity_plan(
    *,
    project_path: str,
    approvals: Any = ...,
    desired: dict[str, Any] = ...,
    desired_path: str = ...,
    observed: Any = ...,
) -> dict[str, Any]:
    """Host-side hash-bound plan of managed logical connectivity; derived wire geometry is not a plan key."""


# sch.query  effect=read
def sch_query(*, expression: str, path: str, limit: int = 200) -> dict[str, Any]:
    """Run Altium's schematic query language on a SchDoc (current-document scope, Refresh(false), never applied)..."""


# schematic.annotate.apply  effect=write-design
def schematic_annotate_apply(
    *,
    expected_plan_hash: str,
    mode: str = ...,
    order: str = ...,
    paths: list[Any] = ...,
    project_path: str = ...,
    renumber: bool = ...,
    start_index: int = ...,
) -> dict[str, Any]:
    """Write exactly the planned designators through the SCH object API, save, reopen, read every designator back and..."""


# schematic.annotate.plan  effect=read
def schematic_annotate_plan(
    *,
    artifact_path: str = ...,
    mode: str = ...,
    order: str = ...,
    paths: list[Any] = ...,
    project_path: str = ...,
    renumber: bool = ...,
    start_index: int = ...,
) -> dict[str, Any]:
    """Annotate schematics plan: old -> new designators for unannotated parts (or reset all / duplicates), processing..."""


# schematic.apply  effect=write-design
def schematic_apply(
    *,
    operations: list[Any],
    path: str,
    allow_delete: bool = False,
    compare: bool = False,
    expected_sha256: str = ...,
    if_hash: str = ...,
) -> dict[str, Any]:
    """Backup-first SchDoc wire/bus/label/port/power/graphic/directive (No ERC, differential pair, parameter set, blanket..."""


# schematic.block.apply  effect=write-design
def schematic_block_apply(
    *,
    expected_sha256: str,
    path: str,
    allow_delete: bool = False,
    allow_update: bool = False,
    delete_stable_ids: list[Any] = ...,
    instances: list[Any] = ...,
) -> dict[str, Any]:
    """Create or update native reusable/hierarchical block instances with rollback and close/reopen readback; instances..."""


# schematic.block.from_sheet  effect=read
def schematic_block_from_sheet(
    *,
    child_path: str,
    stable_id: str,
    at_nm: Any = ...,
    mode: str = ...,
    name: str = ...,
) -> dict[str, Any]:
    """Create sheet symbol from sheet: read a child SchDoc's ports and return a block instance (entries on the 100 mil..."""


# schematic.block.inspect  effect=read
def schematic_block_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect native reusable and hierarchical sheet symbols, entries and parameters."""


# schematic.block.plan  effect=read
def schematic_block_plan(
    *,
    path: str,
    allow_update: bool = False,
    delete_stable_ids: list[Any] = ...,
    instances: list[Any] = ...,
) -> dict[str, Any]:
    """Read-only desired-state plan for sheet symbols and entries: per instance create/update/unchanged/conflict with field..."""


# schematic.block.sheet_from_symbol.apply  effect=write-design
def schematic_block_sheet_from_symbol_apply(
    *,
    expected_sha256: str,
    path: str,
    stable_id: str,
    project_path: str = ...,
) -> dict[str, Any]:
    """Create sheet from sheet symbol: new child SchDoc made by Altium, one port per sheet entry, added to the project..."""


# schematic.block.sheet_from_symbol.plan  effect=read
def schematic_block_sheet_from_symbol_plan(
    *,
    expected_sha256: str,
    path: str,
    stable_id: str,
    project_path: str = ...,
) -> dict[str, Any]:
    """Create sheet from sheet symbol, plan: the child SchDoc named by the symbol's file name, one port per entry, and its..."""


# schematic.block.sync.apply  effect=write-design
def schematic_block_sync_apply(
    *,
    expected_child_sha256: str,
    expected_sha256: str,
    path: str,
    stable_id: str,
    direction: str = ...,
    io_from: str = ...,
    renames: list[Any] = ...,
) -> dict[str, Any]:
    """Synchronize sheet entries and ports: apply a sync plan to the parent and child SchDoc (both hash-bound, backed up..."""


# schematic.block.sync.plan  effect=read
def schematic_block_sync_plan(
    *,
    path: str,
    stable_id: str,
    direction: str = ...,
    expected_child_sha256: str = ...,
    expected_sha256: str = ...,
    io_from: str = ...,
    renames: list[Any] = ...,
) -> dict[str, Any]:
    """Synchronize sheet entries and ports, plan: for one sheet symbol and its existing child SchDoc, the renames, I/O-type..."""


# schematic.channels.apply  effect=write-design
def schematic_channels_apply(*, desired: dict[str, Any], expected_plan_hash: str, project_path: str) -> dict[str, Any]:
    """Apply a hash-bound channels plan (sheet-symbol Repeat designators, project channel naming), compile, empty second..."""


# schematic.channels.inspect  effect=read
def schematic_channels_inspect(*, project_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Compile a multi-channel project; read back its Repeat() sheet symbols, channel naming options and compiled channels..."""


# schematic.channels.plan  effect=read
def schematic_channels_plan(*, desired: dict[str, Any], project_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Multi-channel plan: Repeat(name,first,last) on sheet symbols and the project channel/room naming options against the..."""


# schematic.component_links.apply  effect=write-design
def schematic_component_links_apply(
    *,
    expected_plan_hash: str,
    expected_sha256: str,
    path: str,
    operations: list[Any] = ...,
) -> dict[str, Any]:
    """Relocate native SchDoc component source and footprint links with rollback and readback."""


# schematic.component_links.inspect  effect=read
def schematic_component_links_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect native source-library and footprint datafile links on SchDoc components."""


# schematic.component_links.plan  effect=read
def schematic_component_links_plan(*, expected_sha256: str, path: str, operations: list[Any] = ...) -> dict[str, Any]:
    """Hash-bound plan for relocating SchDoc component source and footprint library links."""


# schematic.connectivity.inspect  effect=read
def schematic_connectivity_inspect(
    *,
    artifact_path: str = ...,
    compile: bool = True,
    project_path: str = ...,
) -> dict[str, Any]:
    """Inspect compiled schematic parts, nets, classes and harness-derived connectivity."""


# schematic.coords.round.apply  effect=write-design
def schematic_coords_round_apply(*, if_hash: str, path: str, grid: str = ..., out_dir: str = ...) -> dict[str, Any]:
    """Snap off-grid schematic coordinates to a grid, hash-bound"""


# schematic.coords.round.plan  effect=read
def schematic_coords_round_plan(*, path: str, grid: str = ...) -> dict[str, Any]:
    """Plan snapping off-grid schematic coordinates to a grid"""


# schematic.document.set-sheet  effect=write-design
def schematic_document_set_sheet(
    *,
    expected_sha256: str,
    path: str,
    style: str,
    custom_height_nm: int = ...,
    custom_width_nm: int = ...,
    orientation: str = ...,
    use_custom: bool = False,
) -> dict[str, Any]:
    """Hash-bound SchDoc sheet style/orientation/custom size"""


# schematic.inspect  effect=read
def schematic_inspect(
    *,
    artifact_path: str = ...,
    include_native_parameters: bool = False,
    include_primitives: bool = False,
    max_primitives: Any = ...,
    page_limit: int = ...,
    page_offset: int = 0,
    path: str = ...,
) -> dict[str, Any]:
    """Inspect bounded SchDoc primitive inventories through typed ISch_Document APIs."""


# schematic.junctions.cross.apply  effect=write-design
def schematic_junctions_cross_apply(
    *,
    if_hash: str,
    mode: str,
    path: str,
    grid: str = ...,
    out_dir: str = ...,
) -> dict[str, Any]:
    """Add, remove or T-split cross junctions, hash-bound"""


# schematic.junctions.cross.plan  effect=read
def schematic_junctions_cross_plan(*, path: str) -> dict[str, Any]:
    """List 4-way wire crossings with/without junction"""


# schematic.library.make  effect=write-design
def schematic_library_make(*, output_path: str, path: str) -> dict[str, Any]:
    """Design » Make Schematic Library: write one new SchLib with every symbol the SchDoc's project uses (quiet), read back..."""


# schematic.parts_update.apply  effect=write-design
def schematic_parts_update_apply(
    *,
    expected_plan_hash: str,
    expected_sha256: str,
    library_path: str,
    path: str,
    designators: list[Any] = ...,
    keep_parameters: list[Any] = ...,
) -> dict[str, Any]:
    """Update exactly the planned parts from the SchLib (unique ID, placement, designator and instance parameters kept)..."""


# schematic.parts_update.plan  effect=read
def schematic_parts_update_plan(
    *,
    expected_sha256: str,
    library_path: str,
    path: str,
    artifact_path: str = ...,
    designators: list[Any] = ...,
    keep_parameters: list[Any] = ...,
) -> dict[str, Any]:
    """Update From Libraries plan: per placed part, the exact symbol, parameter and footprint/model differences against a..."""


# schematic.pin.terminal.dm.hunt  effect=read
def schematic_pin_terminal_dm_hunt(*, project_path: str) -> dict[str, Any]:
    """Receipted live hunt for compiler DM_LocationX/Y on flattened IPart/INetItem pins after DM_Compile"""


# schematic.pin.terminal.hunt  effect=read
def schematic_pin_terminal_hunt(*, project_path: str, path: str = ...) -> dict[str, Any]:
    """Receipted live hunt for a native sheet-space pin terminal on placed component pin children"""


# schematic.pin.terminal.svg.hunt  effect=read
def schematic_pin_terminal_svg_hunt(*, artifact_directory: str, project_path: str) -> dict[str, Any]:
    """Receipted hunt for pin UniqueIDs in Altium-authored sheet SVG group ids"""


# schematic.pin_swap_groups.apply  effect=write-design
def schematic_pin_swap_groups_apply(*, expected_sha256: str, path: str, operations: list[Any] = ...) -> dict[str, Any]:
    """Set swap groups on placed schematic pins (pin, part, part-pin and differential-pair swap IDs), hash-bound, with..."""


# schematic.pin_swap_groups.inspect  effect=read
def schematic_pin_swap_groups_inspect(*, path: str, stable_ids: list[str] = ...) -> dict[str, Any]:
    """Read the swap groups of placed schematic pins (pin, part, part-pin and differential-pair swap IDs) without mutation."""


# schematic.plan  effect=read
def schematic_plan(
    *,
    operations: list[Any],
    path: str,
    allow_delete: bool = False,
    compare: bool = False,
    expected_sha256: str = ...,
    if_hash: str = ...,
) -> dict[str, Any]:
    """Hash-bound desired-state SchDoc primitive plan with stable-ID ownership and protected deletion; compare=true..."""


# schematic.port_refs.apply  effect=write-design
def schematic_port_refs_apply(*, expected_sheets_sha256: str, mode: str, project_path: str = ...) -> dict[str, Any]:
    """Add or remove port cross references for the whole project through Altium's own Port Cross Reference command..."""


# schematic.port_refs.inspect  effect=read
def schematic_port_refs_inspect(*, project_path: str = ...) -> dict[str, Any]:
    """Read every port of the project's schematic sheets with its in-session cross reference text (empty after a reload..."""


# schematic.sheet_book.accept  effect=approve, restricted
def schematic_sheet_book_accept(
    *,
    project_path: str,
    target_path: str,
    expected_state_sha256: str = ...,
    pages: list[str] = ...,
    project: bool = False,
    state_path: str = ...,
) -> dict[str, Any]:
    """Operator keep: re-baseline a candidate or work-root book state to the current native bytes of named pages and/or the..."""


# schematic.sheet_book.apply  effect=write-design
def schematic_sheet_book_apply(
    *,
    expected_plan_hash: str,
    plan_path: str,
    allowed_compile_warnings: list[Any] = ...,
    library_hashes_path: str = ...,
    library_key: str = ...,
    library_path: str = ...,
    plan_artifact_path: str = ...,
    project_path: str = ...,
    receipt_path: str = ...,
    schlib_bundle_path: str = ...,
    state_path: str = ...,
    target_path: str = ...,
    template_path: str = ...,
) -> dict[str, Any]:
    """0.2.0 first-book and incremental page apply for candidate or daily work-root projects (never release roots) with..."""


# schematic.sheet_book.plan  effect=read
def schematic_sheet_book_plan(
    *,
    library_path: str,
    plan_path: str,
    project_path: str,
    target_path: str,
    emit_change_set: bool = False,
    library_hashes_path: str = ...,
    library_key: str = ...,
    plan_artifact_path: str = ...,
    schlib_bundle_path: str = ...,
    state_path: str = ...,
    template_path: str = ...,
) -> dict[str, Any]:
    """Read-only 0.2.0 book plan for candidate or daily work-root projects with exact published SchLib and per-document..."""


# schematic.sheet_plan.apply  effect=write-design
def schematic_sheet_plan_apply(
    *,
    expected_plan_hash: str,
    library_path: str,
    plan_path: str,
    project_path: str,
    target_path: str,
    approval_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    capture_directory: str = ...,
    library_hashes_path: str = ...,
    library_key: str = ...,
    netlist_path: Any = ...,
    operator_approval: Any = ...,
    plan_artifact_path: str = ...,
    receipt_path: str = ...,
    schlib_bundle_path: str = ...,
    state_path: str = ...,
    template_path: str = ...,
) -> dict[str, Any]:
    """Transactionally apply one sheet plan, compile it natively, compare compiler connectivity and roll back byte-exact on..."""


# schematic.sheet_plan.plan  effect=read
def schematic_sheet_plan_plan(
    *,
    library_path: str,
    plan_path: str,
    project_path: str,
    target_path: str,
    artifact_path: str = ...,
    emit_change_set: bool = False,
    library_hashes_path: str = ...,
    library_key: str = ...,
    plan_artifact_path: str = ...,
    schlib_bundle_path: str = ...,
    state_path: str = ...,
    template_path: str = ...,
) -> dict[str, Any]:
    """Create a stable-address semantic plan against the last managed sheet state."""


# schematic.sheet_plan.pull  effect=read
def schematic_sheet_plan_pull(
    *,
    output_path: str,
    target_path: str,
    artifact_path: str = ...,
    state_path: str = ...,
) -> dict[str, Any]:
    """Verify managed native object identities and reproduce the applied sheet plan (byte-exact meta), bound to the current..."""


# schematic.sheet_plan.validate  effect=read
def schematic_sheet_plan_validate(
    *,
    plan_path: str,
    artifact_path: str = ...,
    library_hashes_path: str = ...,
    library_key: str = ...,
    schlib_bundle_path: str = ...,
) -> dict[str, Any]:
    """Validate org.etch.sheet-drawing-plan geometry, crossing doctrine, same-sheet net-label policy and hash-bound library..."""


# schematic.sheets.apply  effect=write-design
def schematic_sheets_apply(
    *,
    expected_sheets_sha256: str,
    document_number: str = ...,
    order: str = ...,
    parameters: dict[str, Any] = ...,
    project_path: str = ...,
    sheet_order: list[Any] = ...,
    template_mode: str = ...,
    template_path: str = ...,
) -> dict[str, Any]:
    """Number the project's sheets by an order rule (project, name or explicit; SheetNumber/SheetTotal and an optional..."""


# schematic.sheets.inspect  effect=read
def schematic_sheets_inspect(
    *,
    document_number: str = ...,
    order: str = ...,
    parameters: dict[str, Any] = ...,
    project_path: str = ...,
    sheet_order: list[Any] = ...,
    template_mode: str = ...,
    template_path: str = ...,
) -> dict[str, Any]:
    """Read every project sheet's document parameters (SheetNumber, SheetTotal, DocumentNumber, title-block fields), local..."""


# schematic.topology.inspect  effect=read
def schematic_topology_inspect(
    *,
    artifact_path: str = ...,
    compile: bool = True,
    project_path: str = ...,
) -> dict[str, Any]:
    """Inspect native bus, bus-entry, signal-harness, connector-entry and compiled harness-definition topology."""


# schematic.unions.apply  effect=write-design
def schematic_unions_apply(
    *,
    expected_sha256: str,
    if_hash: str,
    break_indexes: Any = ...,
    create: list[Any] = ...,
    path: str = ...,
) -> dict[str, Any]:
    """Apply a union plan: typed UnionIndex setter, rollback."""


# schematic.unions.inspect  effect=read
def schematic_unions_inspect(*, all_objects: bool = False, artifact_path: str = ..., path: str = ...) -> dict[str, Any]:
    """Read-only SchDoc union census (UnionIndex groups)."""


# schematic.unions.plan  effect=read
def schematic_unions_plan(*, break_indexes: Any = ..., create: list[Any] = ..., path: str = ...) -> dict[str, Any]:
    """Hash-bound plan to create/break SchDoc unions."""


# symbol.placement.apply  effect=write-design
def symbol_placement_apply(
    *,
    expected_desired_hash: str,
    expected_library_hash: str,
    library_path: str,
    project_path: str,
    desired: dict[str, Any] = ...,
    desired_path: str = ...,
    placement: dict[str, Any] = ...,
    placement_path: str = ...,
) -> dict[str, Any]:
    """Instantiate missing components from a hash-bound SchLib; existing symbols are never moved."""


# symbol.placement.plan  effect=read
def symbol_placement_plan(
    *,
    catalog: Any = ...,
    desired: dict[str, Any] = ...,
    desired_path: str = ...,
    library_path: str = ...,
    observed: Any = ...,
) -> dict[str, Any]:
    """Host-side hash-bound plan of managed symbol instances bound to SchLib addresses; XY is derived and never a plan key."""
