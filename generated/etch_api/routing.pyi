"""etch API stubs, family routing (37 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# pcb.diff_pairs.apply  effect=write-design
def pcb_diff_pairs_apply(
    *,
    expected_sha256: str,
    path: str,
    class_name: str = ...,
    pairs: list[Any] = ...,
    patterns: list[Any] = ...,
    **extra: Any,
) -> dict[str, Any]:
    """Hash-bound differential pairs from nets: create, rename, re-pole or delete native pairs and set the optional..."""


# pcb.diff_pairs.plan  effect=read
def pcb_diff_pairs_plan(
    *,
    path: str,
    class_name: str = ...,
    pairs: list[Any] = ...,
    patterns: list[Any] = ...,
    **extra: Any,
) -> dict[str, Any]:
    """Read-only differential-pair plan from nets: pairs found by suffix patterns (_P/_N, +/-, _DP/_DN or any A/B) and/or..."""


# pcb.pads.unused.apply  effect=write-design
def pcb_pads_unused_apply(
    *,
    expected_sha256: str,
    path: str,
    drc: bool = False,
    expected_selection_sha256: str = ...,
    full: bool = False,
    include_outer: bool = False,
    mode: str = ...,
    nets: list[Any] = ...,
    objects: str = ...,
) -> dict[str, Any]:
    """Hash-bound remove/restore of unused pad shapes through the via/pad stack (IsPadRemoved per layer), save, reopen and..."""


# pcb.pads.unused.plan  effect=read
def pcb_pads_unused_plan(
    *,
    path: str,
    full: bool = False,
    include_outer: bool = False,
    mode: str = ...,
    nets: list[Any] = ...,
    objects: str = ...,
) -> dict[str, Any]:
    """Read-only plan of unused pad shapes on vias and through-hole pads: per signal layer, remove the pad where no..."""


# pcb.planes.apply  effect=write-design
def pcb_planes_apply(
    *,
    expected_sha256: str,
    managed_prefix: str,
    path: str,
    internal_planes: list[Any] = ...,
    split_planes: list[Any] = ...,
    split_region_nets: list[Any] = ...,
    teardrops: list[Any] = ...,
) -> dict[str, Any]:
    """Manage internal planes and ownership-scoped split planes with exact rollback/readback; explicit teardrop topology..."""


# pcb.planes.inspect  effect=read
def pcb_planes_inspect(*, path: str, artifact_path: str = ..., managed_prefix: str = ...) -> dict[str, Any]:
    """Inspect internal-plane assignments, split-plane polygons and native teardrop state."""


# pcb.readouts.inspect  effect=read
def pcb_readouts_inspect(
    *,
    path: str,
    artifact_path: str = ...,
    limit: int = 2000,
    nets: list[str] = ...,
) -> dict[str, Any]:
    """Read-only Altium readouts per net, xSignal and differential pair: routed length (IPCB_Net2 RoutedLength64), signal..."""


# pcb.routing.constraints.apply  effect=write-design
def pcb_routing_constraints_apply(
    *,
    expected_sha256: str,
    path: str,
    allow_replace: bool = False,
    batch_check: list[Any] = ...,
    remove: list[Any] = ...,
    rules: list[Any] = ...,
) -> dict[str, Any]:
    """Apply typed width, differential-pair, length, matched-length, stub, clearance and impedance constraints; no..."""


# pcb.routing.context  effect=read
def pcb_routing_context(
    *,
    path: str,
    area_mm: list[Any] = ...,
    component: str = ...,
    components: list[str] = ...,
    include: list[str] = ...,
    include_pours: bool = False,
    max_rows: int = 400,
    net_class: str = ...,
    nets: list[str] = ...,
) -> dict[str, Any]:
    """Read-only routing context for a caller that routes itself: unrouted connections with pad positions, the dominant..."""


# pcb.routing.corridors  effect=read
def pcb_routing_corridors(
    *,
    path: str,
    from_mm: Any = ...,
    include_pours: bool = False,
    layers: list[str] = ...,
    max_bands: int = 3,
    net: str = ...,
    search_mm: float = 2.0,
    to_mm: Any = ...,
    verify: bool = True,
    width_mm: float = 0,
) -> dict[str, Any]:
    """Read-only free-corridor query for a caller that routes itself: per signal layer, the bands of offsets from a from-to..."""


# pcb.routing.fanout.apply  effect=write-design
def pcb_routing_fanout_apply(
    *,
    components: list[Any],
    expected_sha256: str,
    id: str,
    managed_prefix: str,
    path: str,
    allow_drc_delta: bool = False,
    allow_other_copper_changes: bool = False,
    bga_direction: Any = ...,
    diff_pairs_first: Any = ...,
    direction: str = ...,
    escape_routes: Any = ...,
    nets: list[Any] = ...,
    no_blind_vias: Any = ...,
    outer_two_rows: Any = ...,
    pads_without_nets: Any = ...,
    style: str = ...,
    via_placement: Any = ...,
) -> dict[str, Any]:
    """Refused for now: FANOUT_APPLY_NO_COPPER"""


# pcb.routing.fanout.plan  effect=read
def pcb_routing_fanout_plan(
    *,
    components: list[Any],
    path: str,
    bga_direction: Any = ...,
    diff_pairs_first: Any = ...,
    direction: str = ...,
    escape_routes: Any = ...,
    nets: list[Any] = ...,
    no_blind_vias: Any = ...,
    outer_two_rows: Any = ...,
    pads_without_nets: Any = ...,
    style: str = ...,
    via_placement: Any = ...,
) -> dict[str, Any]:
    """Fanout plan for 1..16 components; optionally 1..32 of their nets: pads per net with and without copper, the Fanout..."""


# pcb.routing.inspect  effect=read
def pcb_routing_inspect(
    *,
    path: str,
    artifact_path: str = ...,
    differential_constraints: list[Any] = ...,
    net_constraints: list[Any] = ...,
    project_path: str = ...,
    sample_limit: int = 1000,
) -> dict[str, Any]:
    """Alias of pcb.advanced.inspect (identical payload): inspect native net/differential-pair routed lengths plus pad..."""


# pcb.routing.interactive.inspect  effect=read
def pcb_routing_interactive_inspect(*, all_keys: bool = False) -> dict[str, Any]:
    """Read-only interactive router preferences: the typed legacy conflict mode, the corner style and the router-related..."""


# pcb.routing.paths.check  effect=read
def pcb_routing_paths_check(
    *,
    path: str,
    primitives: list[Any],
    ignore_prefix: str = ...,
    include_pours: bool = False,
    max_violations: int = 200,
) -> dict[str, Any]:
    """Read-only check of planned tracks, arcs and vias (built in memory, never added) against the board's copper and each..."""


# pcb.routing.process.apply  effect=write-design
def pcb_routing_process_apply(
    *,
    expected_sha256: str,
    id: str,
    managed_prefix: str,
    operation: str,
    path: str,
    allow_drc_delta: bool = False,
    allow_other_copper_changes: bool = False,
    component: str = ...,
    nets: list[Any] = ...,
    route_id: str = ...,
    **extra: Any,
) -> dict[str, Any]:
    """Candidate roots only: run one Altium router command as a process call on a native selection, no input events (fanout..."""


# pcb.routing.quality  effect=read
def pcb_routing_quality(
    *,
    path: str,
    area_mm: list[Any] = ...,
    include_rules: bool = True,
    max_rows: int = 400,
    net_class: str = ...,
    nets: list[str] = ...,
    pairs: list[Any] = ...,
) -> dict[str, Any]:
    """Read-only routing quality report as raw metrics per net, net class and region (no single score): routed length..."""


# pcb.routing.topology.apply  effect=write-design
def pcb_routing_topology_apply(
    *,
    expected_sha256: str,
    managed_prefix: str,
    path: str,
    allow_stale_pour_rows: bool = False,
    drc: bool = False,
    drc_allowed_new: int = 0,
    reconnect: list[Any] = ...,
    remove_unique_ids: list[Any] = ...,
    repour: str = "none",
    routes: list[Any] = ...,
) -> dict[str, Any]:
    """Hash-bound desired-state route create/update/delete and native primitive net reconnect while preserving unowned copper."""


# pcb.routing.topology.inspect  effect=read
def pcb_routing_topology_inspect(
    *,
    path: str,
    artifact_path: str = ...,
    copper_only: bool = False,
    managed_prefix: str = ...,
) -> dict[str, Any]:
    """Inspect exact native track, arc and via topology with stable identities, layers and nets; every record carries..."""


# pcb.routing.tuning.apply  effect=write-design
def pcb_routing_tuning_apply(
    *,
    clearance_nm: int,
    expected_sha256: str,
    path: str,
    drc: bool = True,
    repour: Literal["auto", "never"] = "auto",
    targets: list[Any] = ...,
) -> dict[str, Any]:
    """Hash-bound length tuning with explicit native tracks; one etch tuning ownership per net (re-tune in place), polygon..."""


# pcb.routing.tuning.plan  effect=read
def pcb_routing_tuning_plan(*, clearance_nm: int, path: str, targets: list[Any] = ...) -> dict[str, Any]:
    """Read-only length-tuning plan per net (target_length_nm or match_net) or differential pair (shorter leg to the..."""


# pcb.routing.vias.suggest  effect=read
def pcb_routing_vias_suggest(
    *,
    path: str,
    count: int = 3,
    directions: list[Any] = ...,
    include_pours: bool = False,
    layer: str = ...,
    max_escape_mm: float = 2.0,
    pads: list[str] = ...,
    step_mm: float = 0.05,
    tented: bool = False,
    verify: bool = True,
    via: Any = ...,
    width_mm: float = 0,
) -> dict[str, Any]:
    """Read-only via-site suggestions next to pads or a pad row: per pad the legal through-via centres along each direction..."""


# pcb.silkscreen.apply  effect=write-design
def pcb_silkscreen_apply(
    *,
    expected_sha256: str,
    path: str,
    auto: dict[str, Any] = ...,
    autoposition_route: str = "change",
    clip: dict[str, Any] = ...,
    comment: str = ...,
    components: list[Any] = ...,
    designator: str = ...,
    designator_visibility: Any = ...,
    placements: list[Any] = ...,
) -> dict[str, Any]:
    """Apply designator/comment autoposition, Altium's silkscreen clipping or collision-free designator placement (auto)..."""


# pcb.silkscreen.plan  effect=read
def pcb_silkscreen_plan(
    *,
    path: str,
    auto: dict[str, Any] = ...,
    clip: dict[str, Any] = ...,
    comment: str = ...,
    components: list[Any] = ...,
    designator: str = ...,
    designator_visibility: Any = ...,
    placements: list[Any] = ...,
) -> dict[str, Any]:
    """Plan designator/comment autoposition, silkscreen clipping or collision-free designator placement (auto) with silk..."""


# pcb.stitching.apply  effect=write-design
def pcb_stitching_apply(
    *,
    expected_sha256: str,
    path: str,
    fill_route: Literal["auto", "rebuild", "flood"] = "auto",
    stitching: list[Any] = ...,
) -> dict[str, Any]:
    """Apply desired via-stitching groups through Altium's native stitching smart union and flood, with save/reopen readback."""


# pcb.stitching.inspect  effect=read
def pcb_stitching_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect native via-stitching groups: net, via count, step, via size and clearances."""


# pcb.stitching.plan  effect=read
def pcb_stitching_plan(*, path: str, stitching: list[Any] = ...) -> dict[str, Any]:
    """Compare desired via-stitching groups (one per net) with the native groups and list create, replace, delete or noop."""


# pcb.teardrops.apply  effect=write-design
def pcb_teardrops_apply(
    *,
    expected_sha256: str,
    managed_prefix: str,
    path: str,
    allow_stale_pour_rows: bool = False,
    drc: bool = True,
    repour: Literal["auto", "never"] = "auto",
    teardrops: list[Any] = ...,
) -> dict[str, Any]:
    """Apply reviewed explicit teardrop contours as native net-bound copper regions; idempotent ownership, a DRC guard..."""


# pcb.teardrops.inspect  effect=read
def pcb_teardrops_inspect(*, path: str, artifact_path: str = ..., managed_prefix: str = ...) -> dict[str, Any]:
    """Inspect ownership-scoped native copper-region teardrop topology with exact contours, net and layer."""


# pcb.unions.create  effect=write-design
def pcb_unions_create(
    *,
    expected_sha256: str,
    path: str,
    stable_ids: list[Any] = ...,
    union_index: int = ...,
) -> dict[str, Any]:
    """Create one native simple union from named primitives through Altium's own union allocator, with save/reopen readback."""


# pcb.unions.inspect  effect=read
def pcb_unions_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect the native union table and every UnionIndex group with member fingerprints, and classify which groups etch owns."""


# pcb.unroute.apply  effect=write-design
def pcb_unroute_apply(
    *,
    expected_sha256: str,
    path: str,
    scope: dict[str, Any],
    drc: bool = False,
    expected_selection_sha256: str = ...,
    full: bool = False,
) -> dict[str, Any]:
    """Hash-bound un-route: delete the scope's track/arc/via copper through the object API, save, reopen and re-select to..."""


# pcb.unroute.plan  effect=read
def pcb_unroute_plan(*, path: str, scope: dict[str, Any], full: bool = False) -> dict[str, Any]:
    """Read-only un-route selection by scope (all, net, connection between two pads, component, room): free track/arc/via..."""


# pcb.via_fence.apply  effect=write-design
def pcb_via_fence_apply(
    *,
    expected_sha256: str,
    generators: list[Any],
    managed_prefix: str,
    path: str,
    drc: bool = False,
    drc_allowed_new: int = 0,
    repour: str = "none",
    strict: bool = False,
) -> dict[str, Any]:
    """Hash-bound via fence/shield generators: place the planned vias through the object API under one ownership index per..."""


# pcb.via_fence.plan  effect=read
def pcb_via_fence_plan(*, generators: list[Any], managed_prefix: str, path: str, full: bool = False) -> dict[str, Any]:
    """Read-only via fence/shield generator plan: deterministic via sites along a net's copper (fence, offset + pitch, one..."""


# pcb.xsignals.apply  effect=write-design
def pcb_xsignals_apply(
    *,
    expected_sha256: str,
    path: str,
    between_components: list[Any] = ...,
    classes: list[Any] = ...,
    limit: int = 200,
    xsignals: list[Any] = ...,
    **extra: Any,
) -> dict[str, Any]:
    """Hash-bound xSignals: create from pins or between components, rename, replace or delete native xSignals (board pin..."""


# pcb.xsignals.plan  effect=read
def pcb_xsignals_plan(
    *,
    path: str,
    between_components: list[Any] = ...,
    classes: list[Any] = ...,
    limit: int = 200,
    xsignals: list[Any] = ...,
    **extra: Any,
) -> dict[str, Any]:
    """xSignal plan; without a request it lists every native xSignal (pins, nets, classes, lengths, broken) and xSignal class"""
