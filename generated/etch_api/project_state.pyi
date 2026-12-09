"""etch API stubs, family project_state (3 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# project.options.apply  effect=write-design
def project_options_apply(
    *,
    expected_plan_hash: str,
    approval_path: str = ...,
    artifact_path: str = ...,
    attribution_ledger_path: str = ...,
    desired_path: str = ...,
    journal_path: str = ...,
    plan_path: str = ...,
    project_path: str = ...,
    receipt_path: str = ...,
) -> dict[str, Any]:
    """Apply an exact project-options plan through typed Altium project interfaces on disposable canary candidates (no..."""


# project.options.plan  effect=read
def project_options_plan(
    *,
    artifact_path: str = ...,
    desired_path: str = ...,
    plan_path: str = ...,
    project_path: str = ...,
) -> dict[str, Any]:
    """Build a TOP-tier semantic plan from desired and live native project options; every comparison/ECO/connectivity..."""


# project.options.pull  effect=read
def project_options_pull(*, artifact_path: str = ..., project_path: str = ...) -> dict[str, Any]:
    """Mirror native project comparator/difference visibility, ECO generation, net-identifier, ERC..."""
