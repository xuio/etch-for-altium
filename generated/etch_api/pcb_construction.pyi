"""etch API stubs, family pcb_construction (16 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# library.pvlib.export  effect=write-design
def library_pvlib_export(
    *,
    if_hash: str,
    out_dir: str,
    source: str,
    if_absent: bool = ...,
    name: str = ...,
) -> dict[str, Any]:
    """Export a board's pad/via templates to a new .PvLib; source guarded by if_hash, new file reopened and read back."""


# library.pvlib.inspect  effect=read
def library_pvlib_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect a .PvLib pad/via library: templates with kind, sizes, revision and a content hash; read-only."""


# pcb.board_regions.apply  effect=write-design
def pcb_board_regions_apply(
    *,
    expected_sha256: str,
    path: str,
    layer_stacks: list[Any] = ...,
    regions: list[Any] = ...,
    split_lines: list[Any] = ...,
) -> dict[str, Any]:
    """Hash-bound apply of the pcb.board_regions.plan request: create/delete split lines (Altium rebuilds the regions on..."""


# pcb.board_regions.inspect  effect=read
def pcb_board_regions_inspect(*, path: str) -> dict[str, Any]:
    """Read rigid-flex board regions (name, layer sub-stack, flex, priority, 3D lock, bending lines), outline split lines..."""


# pcb.board_regions.plan  effect=read
def pcb_board_regions_plan(
    *,
    path: str,
    layer_stacks: list[Any] = ...,
    regions: list[Any] = ...,
    split_lines: list[Any] = ...,
) -> dict[str, Any]:
    """Plan rigid-flex board regions: split_lines (the full desired set of outline split lines, board-origin..."""


# pcb.counterholes.apply  effect=write-design
def pcb_counterholes_apply(*, expected_sha256: str, path: str, targets: list[Any] = ...) -> dict[str, Any]:
    """Hash-bound apply of the pcb.counterholes.plan request on plated or non-plated pad holes, then save, reopen, re-plan..."""


# pcb.counterholes.plan  effect=read
def pcb_counterholes_plan(*, path: str, targets: list[Any]) -> dict[str, Any]:
    """Plan pad counterholes: targets [{pad (designator-pad) or at_mm [x, y] (board mm from the board origin), counterholes..."""


# pcb.drill_pairs.apply  effect=write-design
def pcb_drill_pairs_apply(
    *,
    expected_sha256: str,
    path: str,
    allow_replace: bool = False,
    mode: str = ...,
    pairs: list[Any] = ...,
) -> dict[str, Any]:
    """Hash-bound merge or explicit replace of native drill pairs with rollback and exact save/reopen verification; every..."""


# pcb.drill_pairs.inspect  effect=read
def pcb_drill_pairs_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect exact native regular, microvia, backdrill and counterhole layer-pair topology, plot flags and substack..."""


# pcb.embedded_components.apply  effect=write-design
def pcb_embedded_components_apply(*, if_hash: str, path: str, operations: list[Any] = ...) -> dict[str, Any]:
    """Set inner placement, embed parts, add cavities"""


# pcb.embedded_components.inspect  effect=read
def pcb_embedded_components_inspect(*, path: str) -> dict[str, Any]:
    """Read embedded-component layers, cavities and inner parts"""


# pcb.holes.inspect  effect=read
def pcb_holes_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect per-hole back drilling (stop layers, unused stubs, oversize), counterholes on pads and vias, and the..."""


# pcb.padvia_links.inspect  effect=read
def pcb_padvia_links_inspect(*, path: str, artifact_path: str = ..., limit: int = 200) -> dict[str, Any]:
    """Inspect pad/via template links: linked, unlinked, out_of_date, missing_template per pad and via; read-only."""


# pcb.via_types.apply  effect=write-design
def pcb_via_types_apply(
    *,
    expected_sha256: str,
    path: str,
    assign: list[Any] = ...,
    create: list[Any] = ...,
    from_used: bool = ...,
    from_used_kind: str = ...,
) -> dict[str, Any]:
    """Hash-bound apply of the pcb.via_types.plan request: creates drill pairs and sets via low/high layers, then saves..."""


# pcb.via_types.inspect  effect=read
def pcb_via_types_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect the layer-stack via types (native drill pairs); with the vias that use each, the via spans that have no type..."""


# pcb.via_types.plan  effect=read
def pcb_via_types_plan(
    *,
    path: str,
    assign: list[Any] = ...,
    create: list[Any] = ...,
    from_used: bool = False,
    from_used_kind: str = ...,
) -> dict[str, Any]:
    """Plan via-type changes: create types {start_layer, stop_layer, kind}, from_used (one type per used via span without..."""
