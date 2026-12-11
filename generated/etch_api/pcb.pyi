"""etch API stubs, family pcb (56 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# pcb.advanced.inspect  effect=read
def pcb_advanced_inspect(
    *,
    path: str,
    artifact_path: str = ...,
    differential_constraints: list[Any] = ...,
    net_constraints: list[Any] = ...,
    project_path: str = ...,
    sample_limit: int = 1000,
) -> dict[str, Any]:
    """Inspect native pad/via stacks and drills, rigid-flex/bending state, polygons, components and 3D bodies"""


# pcb.assembly_designators.apply  effect=write-design
def pcb_assembly_designators_apply(
    *,
    expected_sha256: str,
    path: str,
    designators: list[str] = ...,
    dry_run: bool = False,
    layer_bottom: str = ...,
    layer_top: str = ...,
    refit: bool = False,
) -> dict[str, Any]:
    """Add a centred, body-fitted .Designator string on the assembly mechanical layer for all or selected components..."""


# pcb.board_setup.inspect  effect=read
def pcb_board_setup_inspect(*, path: str) -> dict[str, Any]:
    """Read a PcbDoc's stackup, design rules, net/component classes, impedance profiles and drill pairs in the exact input..."""


# pcb.board_shape.apply  effect=write-design
def pcb_board_shape_apply(
    *,
    expected_native_hash: str,
    path: str,
    allow_content_outside_board: bool = False,
    allow_large_board: bool = False,
    segments_nm: Any = ...,
    vertices_nm: list[Any] = ...,
) -> dict[str, Any]:
    """Set a validated simple board outline from vertices_nm or ordered line/arc segments_nm (fillets and arcs kept) with..."""


# pcb.collision.check  effect=read
def pcb_collision_check(
    *,
    path: str,
    artifact_path: str = ...,
    include_free_bodies: bool = False,
    max_pairs: int = 20000,
    pairs: list[Any] = ...,
    scope: str = ...,
) -> dict[str, Any]:
    """Read-only native Component Clearance pair verdicts: conservative AABB candidates or declared designator pairs..."""


# pcb.component_links.apply  effect=write-design
def pcb_component_links_apply(
    *,
    expected_plan_hash: str,
    expected_sha256: str,
    path: str,
    operations: list[Any] = ...,
) -> dict[str, Any]:
    """Apply PCB component source-link edits with rollback and readback."""


# pcb.component_links.inspect  effect=read
def pcb_component_links_inspect(
    *,
    path: str,
    artifact_path: str = ...,
    include_internal_units: bool = False,
) -> dict[str, Any]:
    """Inspect native schematic-to-PCB component source-link fields."""


# pcb.component_links.plan  effect=read
def pcb_component_links_plan(*, expected_sha256: str, operations: list[Any], path: str) -> dict[str, Any]:
    """Hash-bound plan for PCB component source-link edits."""


# pcb.connectivity.apply  effect=write-design
def pcb_connectivity_apply(
    *,
    expected_plan_hash: str,
    expected_sha256: str,
    path: str,
    operations: list[Any] = ...,
) -> dict[str, Any]:
    """Apply native PCB net and class edits (incl"""


# pcb.connectivity.inspect  effect=read
def pcb_connectivity_inspect(
    *,
    path: str,
    artifact_path: str = ...,
    include_internal_units: bool = False,
) -> dict[str, Any]:
    """Inspect native PCB nets, assignments, classes and component source links after an in-memory connectivity refresh..."""


# pcb.connectivity.plan  effect=read
def pcb_connectivity_plan(*, expected_sha256: str, operations: list[Any], path: str) -> dict[str, Any]:
    """Hash-bound plan for native PCB net and class edits: ensure/rename/merge/remove nets, remove-empty-nets..."""


# pcb.constraints.clearance.apply  effect=write-design
def pcb_constraints_clearance_apply(
    *,
    expected_sha256: str,
    path: str,
    project_path: str,
    rule_name: str,
    minimum_mm: Any = ...,
    **extra: Any,
) -> dict[str, Any]:
    """Set the minimum of one named clearance constraint of a Constraint Manager board: writes the board's clearance rule..."""


# pcb.constraints.clearance.plan  effect=read
def pcb_constraints_clearance_plan(
    *,
    path: str,
    project_path: str,
    rule_name: str,
    minimum_mm: Any = ...,
    **extra: Any,
) -> dict[str, Any]:
    """Plan a Constraint Manager clearance write: reads the named clearance rule of a Constraint Manager board (current..."""


# pcb.constraints.inspect  effect=read
def pcb_constraints_inspect(
    *,
    path: str,
    include_data: bool = False,
    open_schematic_manager: bool = False,
    project_path: str = ...,
) -> dict[str, Any]:
    """Rule-system readback: whether a PcbDoc (and optionally its project) uses classic design rules or the Constraint..."""


# pcb.constraints.rule.apply  effect=write-design
def pcb_constraints_rule_apply(
    *,
    expected_sha256: str,
    path: str,
    project_path: str,
    rule_name: str,
    values: dict[str, Any],
    kind: str = ...,
    op: str = ...,
    **extra: Any,
) -> dict[str, Any]:
    """Set millimetre values of one named rule of a Constraint Manager board (clearance, width, routing via style..."""


# pcb.constraints.rule.plan  effect=read
def pcb_constraints_rule_plan(
    *,
    path: str,
    project_path: str,
    rule_name: str,
    values: dict[str, Any],
    kind: str = ...,
    op: str = ...,
    **extra: Any,
) -> dict[str, Any]:
    """Plan a Constraint Manager rule write: reads the named rule of a Constraint Manager board (clearance, width, routing..."""


# pcb.constraints.schematic.apply  effect=write-design
def pcb_constraints_schematic_apply(
    *,
    constraints: list[Any],
    path: str,
    project_path: str,
    baseline: dict[str, Any] = ...,
    if_hash: str = ...,
) -> dict[str, Any]:
    """Apply a schematic constraint plan: if_hash must equal the plan's state_hash; folder backup, one manager transaction..."""


# pcb.constraints.schematic.plan  effect=read
def pcb_constraints_schematic_plan(*, constraints: list[Any], path: str, project_path: str) -> dict[str, Any]:
    """Plan schematic constraints etch manages: diffs the flattened manager's etch-commented Width rows per net against..."""


# pcb.constraints.schematic_probe.apply  effect=write-design
def pcb_constraints_schematic_probe_apply(
    *,
    expected_sha256: str,
    path: str,
    project: str,
    baseline: dict[str, Any] = ...,
    mode: str = ...,
    net: str = ...,
) -> dict[str, Any]:
    """Schematic write probe: add_width adds one Width constraint to the flattened document and returns a baseline, remove..."""


# pcb.construction.apply  effect=write-design
def pcb_construction_apply(
    *,
    expected_sha256: str,
    path: str,
    bending_lines: list[Any] = ...,
    pad_stacks: list[Any] = ...,
    polygons: list[Any] = ...,
    replace_bending_lines: bool = False,
    repour: bool = False,
    rigid_flex_advanced: bool = False,
    via_stacks: list[Any] = ...,
) -> dict[str, Any]:
    """Apply durable rigid-flex mode, bending lines, pad/via stacks and polygon priorities through typed native PCB models..."""


# pcb.convert.apply  effect=write-design
def pcb_convert_apply(
    *,
    expected_plan_hash: str,
    expected_sha256: str,
    operations: list[Any],
    path: str,
    explode_route: str = ...,
) -> dict[str, Any]:
    """Apply a pcb.convert plan on the object API with safe-save, close/reopen readback of created and removed objects and..."""


# pcb.convert.plan  effect=read
def pcb_convert_plan(*, expected_sha256: str, operations: list[Any], path: str) -> dict[str, Any]:
    """Hash-bound plan for object conversions: pad-to-via (free through-hole pads), via-to-pad, outline (tracks or a circle..."""


# pcb.cutouts.apply  effect=write-design
def pcb_cutouts_apply(
    *,
    expected_sha256: str,
    path: str,
    plan: dict[str, Any],
    allow_locked_components: bool = False,
    allow_replace_owned: bool = False,
    show_designators: Any = ...,
) -> dict[str, Any]:
    """Create or replace ownership-tagged native board-cutout regions with exact typed readback."""


# pcb.dfm_fix.apply  effect=write-design
def pcb_dfm_fix_apply(
    *,
    expected_sha256: str,
    path: str,
    allow_copper_changes: bool = ...,
    expected_plan_sha256: str = ...,
    fixes: list[Any] = ...,
) -> dict[str, Any]:
    """Apply reviewed DFM fixes only with allow_copper_changes=true, the file hash and the plan hash; typed via/track..."""


# pcb.dfm_fix.plan  effect=read
def pcb_dfm_fix_plan(*, path: str) -> dict[str, Any]:
    """Plan opt-in DFM copper fixes from the board's own rules: annular ring (grow a simple via land) and acute angle..."""


# pcb.eco.plan  effect=read
def pcb_eco_plan(
    *,
    expected_pcb_sha256: str,
    expected_project_sha256: str,
    pcb_path: str,
    plan_path: str,
    project_path: str,
    report_path: str,
    artifact_path: str = ...,
    denied_difference_kinds: Any = ...,
    policy: dict[str, Any] = ...,
    selected_difference_ids: Any = ...,
) -> dict[str, Any]:
    """Compile and persist the complete Altium-native schematic-to-PCB difference set as a provider-bound, ELEVATED plan..."""


# pcb.eco.preview  effect=read
def pcb_eco_preview(
    *,
    expected_pcb_sha256: str,
    expected_project_sha256: str,
    pcb_path: str,
    project_path: str,
    report_path: str = ...,
) -> dict[str, Any]:
    """Run Altium's native comparator and return stable, individually selectable ECO differences without applying them."""


# pcb.eco_from_schematic  effect=write-design
def pcb_eco_from_schematic(
    *,
    journal_path: str,
    pcb_path: str,
    plan_path: str,
    project_path: str,
    receipt_path: str,
    report_path: str,
    second_report_path: str,
    approval_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    denied_difference_kinds: Any = ...,
    expected_pcb_sha256: str = ...,
    expected_plan_hash: str = ...,
    expected_project_sha256: str = ...,
    plan_now: bool = False,
    policy: dict[str, Any] = ...,
    selected_difference_ids: Any = ...,
    show_designators: Any = ...,
) -> dict[str, Any]:
    """Apply an exact approved native ECO plan; Altium's typed Difference.CreateECO and silent ChangeManager execution path..."""


# pcb.footprints_update.apply  effect=write-design
def pcb_footprints_update_apply(
    *,
    expected_plan_hash: str,
    expected_sha256: str,
    library_path: str,
    path: str,
    designators: list[Any] = ...,
) -> dict[str, Any]:
    """Reload exactly the planned footprints from the PcbLib (placement and pad nets kept), save, reopen and re-plan to..."""


# pcb.footprints_update.plan  effect=read
def pcb_footprints_update_plan(
    *,
    expected_sha256: str,
    library_path: str,
    path: str,
    artifact_path: str = ...,
    designators: list[Any] = ...,
) -> dict[str, Any]:
    """Update From PCB Libraries plan: per placed footprint, the pad/primitive/3D-body differences against a PcbLib..."""


# pcb.geometry.distance  effect=read
def pcb_geometry_distance(
    *,
    first: dict[str, Any],
    path: str,
    second: dict[str, Any],
    full: bool = False,
    method: str = ...,
    rule_check: bool = False,
) -> dict[str, Any]:
    """Read-only copper-edge distance between two PCB primitives via IPCB_Board.PrimPrimDistance; F3-proven track/track and..."""


# pcb.grids.apply  effect=write-design
def pcb_grids_apply(
    *,
    expected_sha256: str,
    path: str,
    component_grid_nm: Any = ...,
    custom_grids: list[Any] = ...,
    remove_custom_grids: list[str] = ...,
    snap_grid_nm: Any = ...,
    track_grid_nm: Any = ...,
    units: str = ...,
    via_grid_nm: Any = ...,
    visible_grid_nm: Any = ...,
) -> dict[str, Any]:
    """Set PCB units and standard grids or create/remove typed Cartesian and radial placement grids with native save/readback."""


# pcb.grids.inspect  effect=read
def pcb_grids_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect PCB display units, standard grids, and custom Cartesian/radial placement grids."""


# pcb.impedance.apply  effect=write-design
def pcb_impedance_apply(*, expected_native_hash: str, profiles: list[Any], path: str = ...) -> dict[str, Any]:
    """Define persistent master-layer-stack single-ended/differential impedance profiles and per-layer transmission lines."""


# pcb.initialize  effect=write-design
def pcb_initialize(
    *,
    output_path: str,
    vertices_nm: list[Any],
    allow_content_outside_board: bool = False,
    overwrite: bool = False,
    template_path: str = ...,
) -> dict[str, Any]:
    """Create a clean PcbDoc from a native stackup/rule template or, without template_path, through Altium's own..."""


# pcb.inspect  effect=read
def pcb_inspect(*, artifact_path: str = ..., path: str = ...) -> dict[str, Any]:
    """Inspect board outline (also as board_outline_segments_nm in Altium's own line/arc segment order, ready for..."""


# pcb.layout.replicate.plan  effect=read
def pcb_layout_replicate_plan(
    *,
    path: str,
    source_room: str,
    copper: bool = False,
    placement: bool = True,
    room_shape: bool = True,
    target_rooms: list[Any] = ...,
) -> dict[str, Any]:
    """Multi-channel layout replication (copy room formats): from a source room, plan every matched channel part's pose..."""


# pcb.maintenance.run  effect=write-design
def pcb_maintenance_run(
    *,
    expected_sha256: str,
    operation: Literal["repour-all", "reanalyze-nets", "reset-error-markers", "gloss-selected"],
    path: str,
    id: str = ...,
    managed_prefix: str = ...,
    nets: Any = ...,
    selected_unique_ids: list[str] = ...,
) -> dict[str, Any]:
    """Run native all-polygon repour or exact-selection gloss/teardrop maintenance with backup and close/reopen verification."""


# pcb.mechanical_layers.apply  effect=write-design
def pcb_mechanical_layers_apply(
    *,
    expected_sha256: str,
    path: str,
    dry_run: bool = False,
    layers: list[Any] = ...,
    pairs: list[Any] = True,
    remove_pairs: list[Any] = False,
) -> dict[str, Any]:
    """Set mechanical layers and component layer pairs; object API: enable, rename and set the kind of mechanical layers..."""


# pcb.mechanical_layers.inspect  effect=read
def pcb_mechanical_layers_inspect(*, path: str, all: bool = False) -> dict[str, Any]:
    """List mechanical layers and component layer pairs; layers: native identity Mechanical N, name, enabled, kind; pairs..."""


# pcb.panel.apply  effect=write-design
def pcb_panel_apply(
    *,
    expected_sha256: str,
    panel: dict[str, Any],
    path: str,
    expected_project_sha256: str = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Create or converge a panel PcbDoc: native embedded board array, outline with rails, fiducials, tooling holes..."""


# pcb.panel.inspect  effect=read
def pcb_panel_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect a panel PcbDoc: native embedded board arrays (source document, row/column count and spacing, rotation..."""


# pcb.panel.plan  effect=read
def pcb_panel_plan(*, panel: dict[str, Any], path: str, project_path: str = ...) -> dict[str, Any]:
    """Lay out an N x M panel of a source board (rails, fiducials, tooling holes, V-score or routed tabs) and compare it..."""


# pcb.primitives.apply  effect=write-design
def pcb_primitives_apply(
    *,
    expected_sha256: str,
    path: str,
    dry_run: bool = False,
    place: list[Any] = ...,
    remove: list[str] = ...,
) -> dict[str, Any]:
    """Place, replace or remove keyed free text, fills, solid regions and coordinates on a layer (net optional; layer..."""


# pcb.primitives.inspect  effect=read
def pcb_primitives_inspect(
    *,
    path: str,
    full: bool = False,
    kinds: list[str] = ...,
    layer: str = ...,
    owned_only: bool = False,
    probe_indices: Any = ...,
    probe_tolerance_nm: Any = ...,
    reference_probe: bool = False,
) -> dict[str, Any]:
    """List free PCB text, fills, regions and coordinates; on request (kind dimension) board dimensions with their measured..."""


# pcb.query  effect=read
def pcb_query(*, expression: str, path: str, limit: int = 200) -> dict[str, Any]:
    """Run Altium's PCB query language on a PcbDoc: lexical pre-check (PCB_QUERY_EXPRESSION_INVALID), non-modal native..."""


# pcb.reannotate.apply  effect=write-design
def pcb_reannotate_apply(
    *,
    expected_plan_hash: str,
    path: str,
    order: str = ...,
    project_path: str = ...,
    start_index: int = ...,
) -> dict[str, Any]:
    """Write the planned PCB designators and back-annotate the SchDocs through the object APIs, save, reopen, read back and..."""


# pcb.reannotate.plan  effect=read
def pcb_reannotate_plan(
    *,
    path: str,
    artifact_path: str = ...,
    order: str = ...,
    project_path: str = ...,
    start_index: int = ...,
) -> dict[str, Any]:
    """Positional PCB re-annotation plan (top then bottom, processing order, start index); with the back-annotation to the..."""


# pcb.room.apply  effect=write-design
def pcb_room_apply(
    *,
    expected_sha256: str,
    path: str,
    plan: dict[str, Any],
    allow_locked_components: bool = False,
    allow_replace_owned: bool = False,
    show_designators: Any = ...,
) -> dict[str, Any]:
    """Apply a conflict-free hash-bound reusable-room replication plan with rollback and close/reopen verification."""


# pcb.room.inspect  effect=read
def pcb_room_inspect(
    *,
    path: str,
    artifact_path: str = ...,
    include_components: bool = True,
    include_geometry: bool = True,
    managed_addresses: list[Any] = ...,
    managed_prefix: str = ...,
) -> dict[str, Any]:
    """Inspect native block-instance component classes, placements and ownership-tagged layout primitives."""


# pcb.room.plan  effect=read
def pcb_room_plan(
    *,
    op: str,
    path: str,
    artifact_path: str = ...,
    component_class: str = ...,
    designators: list[str] = ...,
    empty_class: str = ...,
    layer: str = "top",
    layout: str = "grid",
    line_nm: Any = ...,
    margin_mm: float = ...,
    name: str = ...,
    new_component_class: str = ...,
    new_room: str = ...,
    region_nm: Any = ...,
    room: str = ...,
    rooms: list[str] = ...,
    shape: str = "rectangle",
    spacing_mm: float = 1.0,
) -> dict[str, Any]:
    """Room edits (Design > Rooms): wrap/fit a room to its component class or new members (rectangle or hull), slice a room..."""


# pcb.room.verify  effect=read
def pcb_room_verify(
    *,
    path: str,
    plan: dict[str, Any],
    artifact_path: str = ...,
    show_designators: Any = ...,
) -> dict[str, Any]:
    """Verify every native placement, room membership, net and geometry postcondition from a replication plan."""


# pcb.rules.apply  effect=write-design
def pcb_rules_apply(
    *,
    expected_sha256: str,
    path: str,
    allow_replace: bool = False,
    batch_check: list[Any] = ...,
    remove: list[Any] = ...,
    rules: list[Any] = ...,
) -> dict[str, Any]:
    """Create, replace or remove typed scalar design rules; save/reopen readback and rollback; Component Clearance mode..."""


# pcb.rules.export  effect=read
def pcb_rules_export(
    *,
    path: str,
    rules_file: str,
    expected_sha256: str = ...,
    overwrite: bool = False,
) -> dict[str, Any]:
    """Export a board's design rules to a .RUL file through Altium's own Rules Editor (Export Rules..., every rule checked..."""


# pcb.rules.import  effect=write-design
def pcb_rules_import(
    *,
    expected_rules_file_sha256: str,
    expected_sha256: str,
    path: str,
    rules_file: str,
    artifact_path: str = ...,
    expected_rule_names: list[str] = ...,
    mode: str = ...,
) -> dict[str, Any]:
    """Import an Altium-authored .RUL file; through Altium's own Rules Editor (Import Rules..., all file rules, Default..."""


# pcb.stackup.apply  effect=write-design
def pcb_stackup_apply(*, expected_sha256: str, layers: list[Any], path: str) -> dict[str, Any]:
    """Set copper and dielectric properties of the physical stack; a different row count adds/removes unused mid and plane..."""
