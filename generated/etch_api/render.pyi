"""etch API stubs, family render (4 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# render.document  effect=read
def render_document(
    *,
    output_directory: str,
    path: str,
    camera: Any = ...,
    drc: bool = False,
    force: bool = False,
    height: int = 1000,
    highlight: Any = ...,
    layers: list[str] = ...,
    pcb_region_frame: str = ...,
    pcb_region_nm: Any = ...,
    projection: str = ...,
    resource_id: str = ...,
    resource_sha256: str = ...,
    resource_type: Literal["component", "room", "board-region"] = ...,
    sch_region_mils: Any = ...,
    selected_unique_ids: list[str] = ...,
    views: list[str] = ...,
    width: int = 1600,
) -> dict[str, Any]:
    """Render full PcbDoc/SchDoc canvases (and Harness Design WirDoc/LdrDoc sheets, same 2D sheet path) or exact native..."""


# render.library  effect=read
def render_library(
    *,
    output_directory: str,
    path: str,
    camera_distance: Any = ...,
    camera_fov_deg: Any = ...,
    components: list[str] = ...,
    force: bool = False,
    formats: list[str] = ...,
    height: int = 1000,
    layers: list[str] = ...,
    projection: str = ...,
    views: list[str] = ...,
    width: int = 1600,
) -> dict[str, Any]:
    """Batch PcbLib/SchLib rendering through Altium-native painters: exact-resolution PcbLib RenderToDC PNG plus typed..."""


# render.schdoc.vector.probe  effect=read
def render_schdoc_vector_probe(**extra: Any) -> dict[str, Any]:
    """Receipted live hunt for an Altium-authored SchDoc vector path (ISCHPainter/Export_ToSvg, document painter COM..."""


# visual.inspect  effect=read
def visual_inspect(
    *,
    manifest_path: str,
    output_directory: str,
    path: str,
    semantic_artifact_path: str,
    components: list[str] = ...,
    force: bool = ...,
    height: int = ...,
    layers: Any = ...,
    resource_id: str = ...,
    resource_sha256: str = ...,
    resource_type: str = ...,
    selected_unique_ids: list[str] = ...,
    symbols: list[Any] = ...,
    target_label: str = ...,
    views: Any = ...,
    width: int = ...,
) -> dict[str, Any]:
    """Create a hash-bound native Altium visual-inspection manifest combining editor captures, exact target identity and..."""
