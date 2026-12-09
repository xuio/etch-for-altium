"""etch API stubs, family operations (4 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# plan.approve  effect=approve, restricted
def plan_approve(
    *,
    assertion_path: str,
    tier: str,
    approval_path: str = ...,
    artifact_path: str = ...,
    directive_ref: str = ...,
    plan_id: str = ...,
    plan_path: str = ...,
    review_path: str = ...,
) -> dict[str, Any]:
    """Emit a shared-.NET exact plan/policy/provider-bound approval decision from a plugin-pinned channel principal..."""


# plan.attribution.query  effect=read
def plan_attribution_query(*, receipt_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Query the complete principal/channel/directive/hash lineage from an apply receipt without touching Altium."""


# plan.reject  effect=approve, restricted
def plan_reject(
    *,
    artifact_path: str = ...,
    channel: str = ...,
    directive_ref: str = ...,
    plan_id: str = ...,
    plan_path: str = ...,
    principal: str = ...,
    reason: str = ...,
    rejection_path: str = ...,
    review_path: str = ...,
) -> dict[str, Any]:
    """Emit a hash-bound headless rejection sidecar against an exact plan/review pair with principal, channel and reason."""


# plan.review  effect=read
def plan_review(
    *,
    artifact_path: str = ...,
    plan_id: str = ...,
    plan_path: str = ...,
    review_path: str = ...,
) -> dict[str, Any]:
    """Review any exact hash-bound managed plan without Altium UI or object-model access and emit a durable sidecar."""
