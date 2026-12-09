"""etch API stubs, family draftsman (12 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# design.draftsman.apply  effect=write-design
def design_draftsman_apply(
    *,
    pdf_path: str,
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
    receipt_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Apply a clean candidate Draftsman plan; typed drill-documentation setters, view preflight, durable journal, byte..."""


# design.draftsman.capture  effect=read
def design_draftsman_capture(
    *,
    manifest_path: str,
    objects_path: str,
    output_directory: str,
    page_address: str,
    path: str,
    force: bool = False,
    height: int = 1000,
    width: int = 1600,
) -> dict[str, Any]:
    """Resolve an IR page address to the exact native CurrentPage object and capture it through the established native..."""


# design.draftsman.drawing.apply  effect=write-design
def design_draftsman_drawing_apply(
    *,
    expected_plan_hash: str,
    journal_path: str,
    path: str,
    receipt_path: str,
    approval_path: str = ...,
    attribution_ledger_path: str = ...,
    desired: dict[str, Any] = ...,
    pcb_path: str = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Apply a drawing plan through the typed, metadata-public Draftsman model without focus or template items: create and..."""


# design.draftsman.drawing.export  effect=read
def design_draftsman_drawing_export(*, path: str, pdf_path: str) -> dict[str, Any]:
    """Export every sheet of a saved Draftsman drawing to one PDF through the typed silent PDF export of the Draftsman..."""


# design.draftsman.drawing.plan  effect=read
def design_draftsman_drawing_plan(
    *,
    path: str,
    desired: dict[str, Any] = ...,
    pcb_path: str = ...,
    plan_path: str = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Plan a Draftsman assembly or fabrication drawing from a desired spec (pages of assembly/fabrication views, BOM..."""


# design.draftsman.initialize  effect=write-design
def design_draftsman_initialize(
    *,
    observed_bundle_path: str,
    path: str,
    pcb_path: str,
    pdf_path: str,
    project_path: str,
    receipt_path: str,
    template_path: str,
    items: list[Any] = ...,
) -> dict[str, Any]:
    """Create and bind a candidate PCBDwf from an explicit native template, then prove strict pull and native PDF export."""


# design.draftsman.plan  effect=read
def design_draftsman_plan(
    *,
    desired_bundle_path: str,
    observed_bundle_path: str,
    path: str,
    artifact_path: str = ...,
    plan_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Build an Altium-free Draftsman plan; exact native, desired, observed, policy and provider guards, including typed..."""


# design.draftsman.pull  effect=read
def design_draftsman_pull(
    *,
    output_directory: str,
    path: str,
    force_refresh: bool = False,
    policy_hash: str = ...,
    snapshot_path: str = ...,
) -> dict[str, Any]:
    """Mirror a saved PCBDwf into strict IR-v2; stable page/item identity, calibrated DIP geometry, typed drill intent..."""


# design.draftsman.query  effect=read
def design_draftsman_query(
    *,
    manifest_path: str,
    objects_path: str,
    artifact_path: str = ...,
    dirty_addresses: list[Any] = ...,
) -> dict[str, Any]:
    """Summarize Draftsman pages/item families and drill documentation; select page-addressed captures from changed..."""


# draftsman.export_pdf  effect=read
def draftsman_export_pdf(**extra: Any) -> dict[str, Any]:
    """Legacy direct export seed; managed release uses the validated OutJob container path."""


# draftsman.initialize  effect=write-design
def draftsman_initialize(**extra: Any) -> dict[str, Any]:
    """Legacy candidate authoring seed; not a managed IR-v2 state operation."""


# draftsman.inspect  effect=read
def draftsman_inspect(**extra: Any) -> dict[str, Any]:
    """Legacy census reader; use design.draftsman.pull/query for managed state and page selection."""
