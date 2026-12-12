"""etch API stubs, family validation (9 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# diagnostic.resolve  effect=read
def diagnostic_resolve(*, artifact_path: str = ..., message_index: int = ..., severity: str = ...) -> dict[str, Any]:
    """Resolve compiler/DRC Messages callbacks to exact live schematic or PCB native objects without replaying UI callbacks."""


# pcb.drc  effect=write-host
def pcb_drc(
    *,
    collision_check: bool = True,
    collision_max_violations: int = ...,
    collision_rule_policy: str = ...,
    enable_kinds: list[Any] = ...,
    path: str = ...,
    report_path: str = ...,
) -> dict[str, Any]:
    """Run typed native batch DRC, clear prior transient violation objects, fail closed on missing reports, prove PcbDoc..."""


# pcb.mechanical.validate  effect=read
def pcb_mechanical_validate(
    *,
    path: str,
    report_path: str,
    artifact_path: str = ...,
    require_clearance_rules: bool = True,
    require_height_rules: bool = True,
    require_models: bool = True,
) -> dict[str, Any]:
    """Validate native model coverage plus Altium component-clearance and height DRC; require multi-view editor review for..."""


# pcb.testpoints.allocate  effect=write-design
def pcb_testpoints_allocate(
    *,
    expected_sha256: str,
    net_names: list[str],
    path: str,
    allow_component_pads: bool = False,
    assembly: bool = False,
    minimum_diameter_nm: int = 500000,
    side: str = ...,
) -> dict[str, Any]:
    """Deterministically allocate exposed existing native pads/vias as testpoints for required nets."""


# pcb.testpoints.inspect  effect=read
def pcb_testpoints_inspect(*, path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Inspect native fabrication/assembly testpoint flags, geometry, obstruction and rule coverage."""


# pcb.testpoints.release  effect=write-design
def pcb_testpoints_release(*, expected_sha256: str, path: str, testpoints: list[Any]) -> dict[str, Any]:
    """Clear testpoint flags that pcb.testpoints.allocate set, given its chosen rows; other rows are refused"""


# pcb.testpoints.validate  effect=read
def pcb_testpoints_validate(
    *,
    path: str,
    artifact_path: str = ...,
    assembly: bool = False,
    drc_report_path: str = ...,
    minimum_diameter_nm: int = 500000,
    net_names: list[str] = ...,
    require_style_rule: bool = True,
    require_usage_rule: bool = True,
) -> dict[str, Any]:
    """Validate net coverage, physical access, minimum size and native fabrication testpoint rules."""


# workspace.messages  effect=read
def workspace_messages(
    *,
    artifact_path: str = ...,
    document: str = ...,
    errors_only: bool = False,
    message_class: str = ...,
    page_limit: int = ...,
    page_offset: int = 0,
    severity: str = ...,
    text_contains: str = ...,
) -> dict[str, Any]:
    """Return a filtered, paged snapshot of Altium's native Messages panel."""


# workspace.messages.clear  effect=write-host
def workspace_messages_clear() -> dict[str, Any]:
    """Clear obsolete native Messages-panel entries with immediate count readback; job diagnostics preserve a bounded..."""
