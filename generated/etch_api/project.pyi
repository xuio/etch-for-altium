"""etch API stubs, family project (26 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# design.snippet.create.apply  effect=write-design
def design_snippet_create_apply(
    *,
    designators: list[Any],
    expected_sha256: str,
    name: str,
    path: str,
    snippet_dir: str,
    include_copper: bool = ...,
) -> dict[str, Any]:
    """Create a schematic snippet: a local snippet file from named SchDoc components through Altium's native snippet writer..."""


# design.snippet.create.plan  effect=read
def design_snippet_create_plan(
    *,
    designators: list[Any],
    name: str,
    path: str,
    snippet_dir: str,
    include_copper: bool = ...,
) -> dict[str, Any]:
    """Plan a local snippet: read-only; resolves named components of a SchDoc (PcbDoc: planned with a warning, Altium..."""


# design.snippet.inspect  effect=read
def design_snippet_inspect(*, snippet_dir: str) -> dict[str, Any]:
    """List local snippet files: kind, size and SHA-256 of every SchDoc/PcbDoc file in a snippet folder; no document is opened."""


# design.snippet.place.apply  effect=write-design
def design_snippet_place_apply(
    *,
    at_mm: list[Any],
    expected_sha256: str,
    path: str,
    snippet: str,
    designators: str = ...,
    show_designators: Any = ...,
) -> dict[str, Any]:
    """Place a local snippet: into a SchDoc/PcbDoc at x/y by native object copy (hash-bound, backup, save/reopen readback..."""


# design.snippet.place.plan  effect=read
def design_snippet_place_plan(*, at_mm: list[Any], path: str, snippet: str, designators: str = ...) -> dict[str, Any]:
    """Plan a snippet placement: read-only; a local snippet into a SchDoc/PcbDoc at x/y, designators and positions, net..."""


# project.compile  effect=read
def project_compile(
    *,
    artifact_path: str = ...,
    include_connectivity: bool = False,
    include_harness_definitions: bool = False,
    load_mode: str = ...,
    max_diagnostics: int = 0,
    page_limit: int = ...,
    page_offset: int = 0,
    project_path: str = ...,
    require_nonvacuous: bool = False,
    **extra: Any,
) -> dict[str, Any]:
    """Compile a named project on Altium's main thread."""


# project.compile.explain  effect=read
def project_compile_explain(
    *,
    previous_snapshot_path: str,
    project_path: str,
    artifact_path: str = ...,
    verify_full: bool = True,
) -> dict[str, Any]:
    """Explain native incremental/full compile selection from source hashes, project graph and Altium compile state"""


# project.compile_diagnostics  effect=read
def project_compile_diagnostics(
    *,
    artifact_path: str = ...,
    include_connectivity: bool = False,
    include_harness_definitions: bool = False,
    load_mode: str = ...,
    max_diagnostics: int = 0,
    page_limit: int = ...,
    page_offset: int = 0,
    project_path: str = ...,
    require_nonvacuous: bool = False,
    **extra: Any,
) -> dict[str, Any]:
    """Compile and return bounded structured messages and violations or an atomic artifact."""


# project.compile_incremental  effect=read
def project_compile_incremental(
    *,
    previous_snapshot_path: str,
    artifact_path: str = ...,
    project_path: str = ...,
    verify_full: bool = True,
) -> dict[str, Any]:
    """Compile the native documents changed since a previous project.snapshot (previous_snapshot_path, required: there is..."""


# project.constraint_manager.migrate  effect=write-design
def project_constraint_manager_migrate(
    *,
    confirm_migration: Any,
    expected_sha256: str,
    project_path: str,
    path: str = ...,
    scope: str = ...,
) -> dict[str, Any]:
    """One-way migration to the Constraint Manager, only with confirm_migration=true and a matching hash"""


# project.convergence.apply  effect=write-design, restricted
def project_convergence_apply(
    *,
    expected_plan_hash: str,
    plan_path: str,
    receipt_path: str,
    request_path: str,
    approval_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    rollback_on_failure: bool = False,
) -> dict[str, Any]:
    """Apply an exact approved composite plan serially through existing gated member transactions, stop at the first failed..."""


# project.convergence.plan  effect=read
def project_convergence_plan(
    *,
    plan_path: str,
    request_path: str,
    artifact_path: str = ...,
    receipt_path: str = ...,
) -> dict[str, Any]:
    """Compose existing per-surface native plans into one explicit library-to-output dependency graph and exact..."""


# project.documents.add  effect=write-design
def project_documents_add(*, expected_project_sha256: str, paths: list[Any], project_path: str = ...) -> dict[str, Any]:
    """Add existing PcbDoc/OutJob/SchDoc/Harness/PcbDwf/WirDoc/LdrDoc documents and SchLib/PcbLib/IntLib/DbLib/SvnDbLib..."""


# project.documents.compare  effect=read
def project_documents_compare(
    *,
    first_path: str,
    first_project_path: str,
    second_path: str,
    detail: bool = False,
    max_rows: int = 200,
    mode: str = ...,
    report_path: str = ...,
    second_project_path: str = ...,
) -> dict[str, Any]:
    """Read-only document comparison (SchDoc vs SchDoc, PcbDoc vs PcbDoc); through Altium's own comparator..."""


# project.import  effect=write-design
def project_import(
    *,
    format: str,
    output_directory: str,
    source_paths: list[str],
    project_name: str = ...,
) -> dict[str, Any]:
    """Import another tool's design (EAGLE; KiCad, PADS and OrCAD are refused until proven) as a new Altium project through..."""


# project.inspect  effect=read
def project_inspect() -> dict[str, Any]:
    """Typed loaded-project document and variant inventory."""


# project.parameters.apply  effect=write-design
def project_parameters_apply(
    *,
    expected_sha256: str,
    variables: dict[str, Any],
    project_path: str = ...,
    remove: list[str] = ...,
) -> dict[str, Any]:
    """Hash-bound create, update, and remove native project variables with save and typed readback."""


# project.parameters.inspect  effect=read
def project_parameters_inspect(*, artifact_path: str = ..., project_path: str = ...) -> dict[str, Any]:
    """Inspect native project variables used by schematic templates and special strings."""


# project.save_probe  effect=write-design
def project_save_probe(*, project_path: str = ..., routes: list[str] = ...) -> dict[str, Any]:
    """Diagnostic: report a project's native write-access state and which native save routes (adapter Save..."""


# project.scaffold.apply  effect=write-design
def project_scaffold_apply(
    *,
    destination: str,
    expected_desired_hash: str,
    desired: dict[str, Any] = ...,
    desired_path: str = ...,
    policy: dict[str, Any] = ...,
) -> dict[str, Any]:
    """Create SchDoc, PcbDoc and OutJob documents in an empty destination from trusted templates or, without one, through..."""


# project.scaffold.plan  effect=read
def project_scaffold_plan(
    *,
    destination: str,
    desired: dict[str, Any] = ...,
    desired_path: str = ...,
    observed: Any = ...,
    policy: dict[str, Any] = ...,
) -> dict[str, Any]:
    """Host-side hash-bound plan for a new-directory project scaffold; schematic paper size comes from policy and each..."""


# project.semantic_diff  effect=read
def project_semantic_diff(*, after_path: str, before_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Compare native project snapshots with document/net/pin changes and rich source bus-entry/harness topology plus..."""


# project.snapshot  effect=read
def project_snapshot(*, artifact_path: str = ..., compile: bool = True, project_path: str = ...) -> dict[str, Any]:
    """Create a deterministic native compiled project/connectivity snapshot for review, diff and replay gates."""


# work.backups.run  effect=destructive, restricted
def work_backups_run(*, path: str, delete: bool = False, keep: int = 1, protect: list[Any] = ...) -> dict[str, Any]:
    """List (default) or delete older .etch-backups copies beside one design file or folder, keeping the newest keep..."""


# work.inventory  effect=read
def work_inventory() -> dict[str, Any]:
    """List the daily work root's slots (one folder per staged local file or project): size, age, design-document hashes..."""


# work.remove  effect=destructive, restricted
def work_remove(*, paths: list[str] = ...) -> dict[str, Any]:
    """Remove whole daily work-root slots; refuses the root, release roots, unknown folders and slots with a document open..."""
