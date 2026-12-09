"""etch API stubs, family sync (3 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# sync.document.contract  effect=read
def sync_document_contract(*, path: str = ...) -> dict[str, Any]:
    """Return the shared typed save-event classification, stable identity, debounce key, pull action and fail-closed..."""


# sync.mutation_guard.probe  effect=write-design
def sync_mutation_guard_probe(*, path: str = ...) -> dict[str, Any]:
    """Prove every mutating dispatcher action runs inside the central self-write lease and receives a post-action..."""


# sync.self_write_guard.probe  effect=read
def sync_self_write_guard_probe(*, path: str = ...) -> dict[str, Any]:
    """Prove the cross-assembly self-write lease and exact file-hash suppression state without modifying the candidate document"""
