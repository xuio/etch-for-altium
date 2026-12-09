"""etch API stubs, family harness_multiboard (22 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# harness.apply  effect=write-design
def harness_apply(
    *,
    expected_sha256: str,
    operations: list[Any],
    path: str,
    allow_delete: bool = False,
    compare: bool = False,
) -> dict[str, Any]:
    """Create native signal-harness and harness-connector objects (entries on the left, right, top or bottom; side 0-3)..."""


# harness.document.create  effect=write-design
def harness_document_create(
    *,
    kind: str,
    path: str,
    expected_project_sha256: str = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Create an empty Harness Design wiring diagram (*.WirDoc) or layout drawing (*.LdrDoc); through Altium's own..."""


# harness.document.inspect  effect=read
def harness_document_inspect(*, path: str) -> dict[str, Any]:
    """Read a Harness Design wiring diagram or layout drawing: native kind, modified state, sheet, object counts and..."""


# harness.inspect  effect=read
def harness_inspect(*, project_path: str = ...) -> dict[str, Any]:
    """Inspect native harness counts, project definitions and the Harness Design documents (wiring diagrams, layout..."""


# harness.wiring.apply  effect=write-design
def harness_wiring_apply(
    *,
    expected_sha256: str,
    path: str,
    connectors: list[Any] = ...,
    wires: list[Any] = ...,
) -> dict[str, Any]:
    """Write Harness Design wiring diagram content (*.WirDoc): harness connectors with pins and pin-to-pin harness wires..."""


# multiboard.apply  effect=write-design
def multiboard_apply(
    *,
    expected_connection_count: Any = ...,
    expected_module_count: int = ...,
    expected_sha256: str = ...,
    path: str = ...,
    replace: bool = False,
    template_path: str = ...,
) -> dict[str, Any]:
    """Materialize an MbsDoc from a reviewed native template; or an empty one Altium creates itself when template_path is..."""


# multiboard.assembly.apply  effect=write-design
def multiboard_assembly_apply(
    *,
    expected_plan_hash: str,
    expected_sha256: str = ...,
    mate_creates: list[Any] = ...,
    mate_removals: list[Any] = ...,
    mate_updates: list[Any] = ...,
    part_transforms: list[Any] = ...,
    path: str = ...,
    step_parts: list[Any] = ...,
) -> dict[str, Any]:
    """Apply typed IMBA2 transforms and mate operations; backup rollback and forced close/reopen readback; plus add-only..."""


# multiboard.assembly.export  effect=read
def multiboard_assembly_export(*, format: str, output_path: str, path: str, overwrite: bool = False) -> dict[str, Any]:
    """Write a STEP or Parasolid file of a MbaDoc without a dialog: STEP through IMBA2_SDK_Document.Export3DStep, Parasolid..."""


# multiboard.assembly.initialize  effect=write-design
def multiboard_assembly_initialize(
    *,
    path: str,
    empty_template_path: str = ...,
    mba_paths: list[str] = ...,
    pcb_paths: list[str] = ...,
) -> dict[str, Any]:
    """Create a lightweight native MbaDoc (Altium creates it without a template, or from an empty native template) from..."""


# multiboard.assembly.inspect  effect=read
def multiboard_assembly_inspect(*, artifact_path: str = ..., path: str = ...) -> dict[str, Any]:
    """Inspect native MbaDoc parts, transforms, exact bounds and mates through Altium's MultiBoardAssembly typed SDK."""


# multiboard.assembly.mating_candidates  effect=read
def multiboard_assembly_mating_candidates(
    *,
    part_ids: list[Any] = ...,
    path: str = ...,
    ray_radius: float = 1.0,
) -> dict[str, Any]:
    """Resolve stable native board/component mating faces using bounded axis-ray queries for reviewed mate creation."""


# multiboard.assembly.plan  effect=read
def multiboard_assembly_plan(
    *,
    expected_sha256: str,
    mate_creates: list[Any] = ...,
    mate_removals: list[Any] = ...,
    mate_updates: list[Any] = ...,
    part_transforms: list[Any] = ...,
    path: str = ...,
    step_parts: list[Any] = ...,
) -> dict[str, Any]:
    """Plan hash-bound typed native part transforms and stable-face mate create, update and remove operations.; plus..."""


# multiboard.assembly.validate  effect=read
def multiboard_assembly_validate(
    *,
    artifact_path: str = ...,
    clearance_mm: float = 0,
    cross_board_check: bool = True,
    expected_engine: str = ...,
    frame_tolerance_mm: float = ...,
    max_components: int = 400,
    native_cross_check: bool = False,
    path: str = ...,
    scratch_directory: str = ...,
    waiver_path: str = ...,
) -> dict[str, Any]:
    """Etch-side cross-board native-BREP collision check; runs in the installed OCC kernel (primary verdict, engine-tagged..."""


# multiboard.assembly.waivers.apply  effect=write-design
def multiboard_assembly_waivers_apply(
    *,
    expected_sha256: str,
    path: str = ...,
    waiver_path: str = ...,
    waivers: list[Any] = ...,
) -> dict[str, Any]:
    """Write reviewed project-local collision waivers bound to the exact MbaDoc hash and stable collision identity."""


# multiboard.author  effect=write-design
def multiboard_author(**extra: Any) -> dict[str, Any]:
    """Remove native MbsDoc connections and modules with close/reopen verification; a module with attached connections is..."""


# multiboard.erc.check  effect=read
def multiboard_erc_check(*, max_messages: int = ..., project_path: str = ...) -> dict[str, Any]:
    """Run Altium's own ERC of the PrjMbd's MbsDoc (Run ERC, process call with parameters, no dialog) and return the..."""


# multiboard.import_children  effect=write-design
def multiboard_import_children(
    *,
    apply: bool = False,
    expected_sha256: str = ...,
    only: list[str] = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Altium's Import from child projects without the UI: plan the comparator differences of the PrjMbd, or apply them..."""


# multiboard.inspect  effect=read
def multiboard_inspect(
    *,
    artifact_path: str = ...,
    include_native_contract: bool = False,
    path: str = ...,
) -> dict[str, Any]:
    """Inspect MbsDoc modules, virtual modules, connections, conflicts and harness definitions through the native..."""


# multiboard.project.create  effect=write-design
def multiboard_project_create(
    *,
    project_path: str,
    assembly_path: str = ...,
    assembly_pcb_paths: list[str] = ...,
    child_projects: list[str] = ...,
    expected_module_count: int = ...,
    import_children: bool = True,
    system_path: str = ...,
) -> dict[str, Any]:
    """Create a new multi-board project without a template: PrjMbd, MbsDoc and optional MbaDoc made by Altium itself, child..."""


# multiboard.reconcile  effect=write-design
def multiboard_reconcile(**extra: Any) -> dict[str, Any]:
    """Hash-bound native SystemDesigner graphical module/connection reconciliation with native serialization, rollback and..."""


# multiboard.system.apply  effect=write-design
def multiboard_system_apply(
    *,
    expected_plan_hash: str,
    expected_sha256: str,
    connections: Any = ...,
    modules: Any = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Apply a multiboard.system.plan (expected_sha256 + expected_plan_hash): create the modules, bind them to their child..."""


# multiboard.system.plan  effect=read
def multiboard_system_plan(*, connections: Any = ..., modules: Any = ..., project_path: str = ...) -> dict[str, Any]:
    """Plan a declarative system diagram on the PrjMbd's MbsDoc: modules bound to child projects (position, size, title)..."""
