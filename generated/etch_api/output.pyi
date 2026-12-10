"""etch API stubs, family output (20 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# cam.verify.capture  effect=read
def cam_verify_capture(*, path: str, artifact_path: str = ..., expected_sha256: str = ...) -> dict[str, Any]:
    """Gate a generated CAM source through typed native inspection and attach build-bound CAMtastic bitmap evidence when..."""


# cam.verify.dialog_probe  effect=read
def cam_verify_dialog_probe(
    *,
    path: str,
    command: str = ...,
    expected_sha256: str = ...,
    timeout_ms: int = 15000,
) -> dict[str, Any]:
    """Candidate-only census and guaranteed dismissal of the CAMtastic bitmap-export dialog for exact build-bound control..."""


# cam.verify.inspect  effect=read
def cam_verify_inspect(*, path: str, artifact_path: str = ..., expected_sha256: str = ...) -> dict[str, Any]:
    """Inspect the current generated CAM source through build-bound CAM structure reader (private overlay) for layer..."""


# design.outjob.apply  effect=write-design
def design_outjob_apply(
    *,
    approval_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    desired_bundle_path: str = ...,
    expected_plan_hash: str = ...,
    journal_path: str = ...,
    observed_bundle_path: str = ...,
    path: str = ...,
    plan_id: str = ...,
    plan_path: str = ...,
    project_path: str = ...,
    receipt_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Apply a clean exact OutJob plan; typed IWSM setters with backup/journal, forced-fault rollback, save/reopen/pull..."""


# design.outjob.plan  effect=read
def design_outjob_plan(
    *,
    desired_bundle_path: str,
    observed_bundle_path: str,
    path: str,
    artifact_path: str = ...,
    plan_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Create a hash-bound low-tier candidate OutJob plan with native/desired/observed guards and fail-closed..."""


# design.outjob.pull  effect=read
def design_outjob_pull(
    *,
    output_directory: str,
    path: str,
    force_refresh: bool = False,
    policy_hash: str = ...,
    project_path: str = ...,
    snapshot_path: str = ...,
) -> dict[str, Any]:
    """Pull saved native OutJob media, settings, generators, parameters, memberships, print order and variants into strict..."""


# outjob.activebom.create  effect=write-design
def outjob_activebom_create(*, bom_path: str, expected_project_sha256: str, project_path: str = ...) -> dict[str, Any]:
    """Create and attach a native ActiveBOM document with project-hash guard, save/readback and rollback."""


# outjob.attach  effect=write-design
def outjob_attach(*, expected_project_sha256: str, path: str, project_path: str = ...) -> dict[str, Any]:
    """Attach an allowlisted OutJob to its candidate project through the typed project model with hash guard, safe-save..."""


# outjob.compatibility_probe  effect=read
def outjob_compatibility_probe(*, path: str, artifact_path: str = ..., project_path: str = ...) -> dict[str, Any]:
    """OutJob compatibility probe: Read native OutJob source, page-options and output-container compatibility state without..."""


# outjob.discover  effect=read
def outjob_discover(*, generator_names: list[str] = ..., project_path: str = ...) -> dict[str, Any]:
    """Enumerate typed project outputers and installed generator identities."""


# outjob.inspect  effect=read
def outjob_inspect(*, path: str, artifact_path: str = ..., project_path: str = ...) -> dict[str, Any]:
    """Inspect every authored OutJob medium, enabled generator, variant, print order and persisted output setting through..."""


# outjob.outputs.apply  effect=write-design
def outjob_outputs_apply(
    *,
    outputs: list[Any],
    path: str,
    expected_plan_sha256: str = ...,
    expected_project_sha256: str = ...,
    expected_sha256: str = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Create or extend a project OutJob with named outputs (schematic-pdf, step, pick-place, gerber, gerber-x2, nc-drill..."""


# outjob.outputs.plan  effect=read
def outjob_outputs_plan(*, outputs: list[Any], path: str, project_path: str = ...) -> dict[str, Any]:
    """Plan the operations that make a project OutJob carry named outputs (schematic-pdf, step, pick-place, gerber..."""


# outjob.run  effect=write-artifact
def outjob_run(
    *,
    output_directory: str,
    path: str,
    open_output: bool = False,
    output_kind: str = ...,
    output_medium: str = ...,
    overwrite_existing: bool = True,
    pdf_page: dict[str, Any] = ...,
    project_path: str = ...,
    strict_outputs: bool = False,
    variant_name: str = ...,
) -> dict[str, Any]:
    """Run any compatible declared container through Altium's native output model (serial IWSM_Outputer generation for..."""


# outjob.validate  effect=read
def outjob_validate(*, path: str, artifact_path: str = ..., project_path: str = ...) -> dict[str, Any]:
    """Fail closed on unresolved OutJob data sources, invalid BOM configuration, unsupported native page formats..."""


# pcb.movie3d.probe  effect=write-design
def pcb_movie3d_probe(*, path: str, movie_index: int = ..., save: bool = ...) -> dict[str, Any]:
    """Diagnostic: run PCB:AddNewKeyFrame (MovieIndex) on a PcbDoc's current view by process call, no input events; report..."""


# project.package.apply  effect=write-artifact
def project_package_apply(
    *,
    archive_path: str,
    project_path: str,
    engine: str = ...,
    library_paths: list[Any] = ...,
    outputs_directory: str = ...,
) -> dict[str, Any]:
    """Bundle a saved project into a new zip: the project file, its documents and project libraries from Altium's project..."""


# project.package.unpack  effect=write-artifact
def project_package_unpack(*, archive_path: str, destination: str) -> dict[str, Any]:
    """Verify a project bundle against its manifest; unpack it into an empty folder inside the work root, refusing entry..."""


# release.run  effect=write-artifact
def release_run(
    *,
    artifact_path: str,
    expected_paths: list[Any],
    expected_products: list[Any],
    output_directory: str,
    output_kind: str,
    output_medium: str,
    path: str,
    plan_hash: str,
    project_path: str,
    run_id: str,
    document_paths: list[str] = ...,
    library_paths: list[str] = ...,
    variant_name: str = ...,
) -> dict[str, Any]:
    """Preflight native OutJob source/project/container bindings; generate into a dedicated empty local root, validate..."""


# si_pi.carriers.capture  effect=write-artifact
def si_pi_carriers_capture(
    *,
    carriers: list[Any],
    expected_outjob_sha256: str,
    expected_pcb_manifest_hash: str,
    expected_pcb_sha256: str,
    expected_project_sha256: str,
    outjob_path: str,
    output_directory: str,
    pcb_bundle_directory: str,
    pcb_path: str,
    policy_hash: str,
    project_path: str,
    receipt_path: str,
    artifact_path: str = ...,
    variant_name: str = ...,
) -> dict[str, Any]:
    """Capture opaque primary IPC-2581 and secondary ODB++ carriers; isolated native Folder Structure media, bound to exact..."""
