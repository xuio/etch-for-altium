"""etch API stubs, family import_export (9 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# pcb.enclosure.apply  effect=write-design
def pcb_enclosure_apply(*, bodies: list[Any], expected_sha256: str, path: str, plan_sha256: str) -> dict[str, Any]:
    """Apply a pcb.enclosure.plan (plan_sha256 + expected_sha256): add, replace or remove the etch-owned free enclosure..."""


# pcb.enclosure.plan  effect=read
def pcb_enclosure_plan(*, bodies: list[Any], path: str) -> dict[str, Any]:
    """Plan enclosure STEP models as etch-owned free 3D bodies on a board (identifier enclosure:<id>, board-origin nm..."""


# pcb.exchange.discover  effect=read
def pcb_exchange_discover(*, probe_paths: list[Any] = ...) -> dict[str, Any]:
    """Inventory installed ImporterManager controllers, document kinds and native headless-file interfaces without opening..."""


# pcb.export  effect=read
def pcb_export(
    *,
    format: str,
    origin: str = ...,
    outjob_path: str = ...,
    output_directory: str = ...,
    output_kind: str = ...,
    output_medium: str = ...,
    project_path: str = ...,
    units: str = ...,
    variant_name: str = ...,
) -> dict[str, Any]:
    """Run installed native DXF/IDF exporters; route STEP through a project OutJob's ExportSTEP outputer (project_path +..."""


# pcb.import  effect=write-design
def pcb_import(
    *,
    expected_sha256: str,
    format: str,
    path: str,
    source_path: str,
    command_parameters: dict[str, Any] = ...,
    curve_tolerance_nm: int = ...,
    default_line_width_nm: int = ...,
    layer_map: dict[str, Any] = ...,
    offset_nm: list[Any] = ...,
    origin: str = ...,
    point_diameter_nm: int = ...,
    units: str = ...,
    unmapped_layer_policy: Any = "error",
    unsupported_entity_policy: Any = "error",
) -> dict[str, Any]:
    """Import DXF headlessly through Altium.Dxf plus typed IPCB factories; or run installed IDF/IPC-2581 importers, with..."""


# pcb.mcad.apply  effect=write-design
def pcb_mcad_apply(
    *,
    expected_sha256: str,
    path: str,
    cutouts: Any = ...,
    height_zones: Any = ...,
    holes: Any = ...,
    keepouts: Any = ...,
    outline: Any = ...,
) -> dict[str, Any]:
    """Write MCAD-owned board outline (lines and arcs), board cutouts, free-pad mounting holes and keepout regions; each..."""


# pcb.mcad.export_step  effect=read
def pcb_mcad_export_step(
    *,
    outjob_path: str,
    output_directory: str,
    overrides: str = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Run the ExportSTEP outputer of a project OutJob with per-run parameter overrides (default: all pad holes included)..."""


# pcb.mcad.inspect  effect=read
def pcb_mcad_inspect(*, path: str, include_vias: bool = False) -> dict[str, Any]:
    """Read the MCAD view of a PcbDoc: origin, thickness, outline contour with arcs, board cutouts (the board shape itself, i.e"""


# schematic.export  effect=read
def schematic_export(
    *,
    format: str,
    out_dir: str,
    output_medium: str,
    path: str,
    outjob_path: str = ...,
    project_path: str = ...,
    variant_name: str = ...,
) -> dict[str, Any]:
    """SchDoc to DWG via a project OutJob"""
