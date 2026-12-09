"""etch API stubs, family state (5 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# schema.inspect  effect=read
def schema_inspect(*, path: str = ...) -> dict[str, Any]:
    """Strictly load a current IR schema or refuse outdated input with an explicit migration command; never auto-upgrade."""


# schema.migration.apply  effect=write-design
def schema_migration_apply(
    *,
    compatibility_path: str = ...,
    destination_path: str = ...,
    expected_compatibility_hash: str = ...,
    expected_destination_sha256: str = ...,
    expected_plan_hash: str = ...,
    expected_receipt_sha256: str = ...,
    expected_source_sha256: str = ...,
    plan_path: str = ...,
    receipt_path: str = ...,
    source_path: str = ...,
) -> dict[str, Any]:
    """Apply exactly one approved migration plan to a separate candidate path with durable receipt, readback and rollback asset"""


# schema.migration.compatibility  effect=read
def schema_migration_compatibility(
    *,
    expected_output_sha256: str = ...,
    output_path: str = ...,
    plan_path: str = ...,
    source_path: str = ...,
) -> dict[str, Any]:
    """Prove an approved migration reverses to the exact source projection before any write."""


# schema.migration.preview  effect=read
def schema_migration_preview(
    *,
    expected_plan_output_sha256: str = ...,
    plan_path: str = ...,
    source_path: str = ...,
    target_version: str = ...,
) -> dict[str, Any]:
    """Preview a registered schema migration as a hash-bound, no-write plan including the complete migrated document."""


# schema.migration.rollback  effect=write-design
def schema_migration_rollback(
    *,
    expected_destination_sha256: str = ...,
    expected_receipt_hash: str = ...,
    expected_rollback_receipt_sha256: str = ...,
    receipt_path: str = ...,
    rollback_receipt_path: str = ...,
) -> dict[str, Any]:
    """Roll back an applied candidate migration from its hash-bound durable receipt and exact backup."""
