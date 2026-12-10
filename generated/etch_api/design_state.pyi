"""etch API stubs, family design_state (8 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# design.state.apply  effect=write-design
def design_state_apply(
    *,
    change_set: dict[str, Any] = ...,
    desired_state_path: str = ...,
    expected_plan_hash: str = ...,
    plan_id: str = ...,
    project_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Apply a reviewed dependency-ordered native change set and require final no-drift convergence"""


# design.state.diff  effect=read
def design_state_diff(*, after_path: str, before_path: str, artifact_path: str = ...) -> dict[str, Any]:
    """Produce stable-identity semantic diffs and explicit loss changes between design-state v2 artifacts of the same..."""


# design.state.inspect  effect=read
def design_state_inspect(
    *,
    artifact_path: str = ...,
    compile: bool = True,
    include_library_primitives: bool = False,
    library_paths: list[str] = ...,
    multiboard_paths: list[str] = ...,
    project_path: str = ...,
    scopes: list[str] = ...,
) -> dict[str, Any]:
    """Inspect canonical versioned native state across selectable project, schematic, PCB, library, BOM, OutJob and..."""


# design.state.plan  effect=read
def design_state_plan(
    *,
    project_path: str,
    change_set: dict[str, Any] = ...,
    desired_state_path: str = ...,
    strict: bool = False,
) -> dict[str, Any]:
    """Build a side-effect-free desired-state plan backed by explicit promoted native change operations"""


# state.moves.capabilities  effect=read
def state_moves_capabilities() -> dict[str, Any]:
    """Return the versioned per-kind native identity and rename routing facts; impossible native identities are explicit..."""


# state.moves.commit  effect=write-design
def state_moves_commit(
    *,
    output_path: str = ...,
    plan_path: str = ...,
    state_path: str = ...,
    verification_path: Any = ...,
) -> dict[str, Any]:
    """Advance history, blessing, receipt and cache continuity bindings only after exact move readback verification."""


# state.moves.plan  effect=read
def state_moves_plan(
    *,
    desired_catalog_path: Any = ...,
    moves_path: Any = ...,
    observed_catalog_path: Any = ...,
    output_path: str = ...,
) -> dict[str, Any]:
    """Build a hash-bound uniform identity-preserving move plan and reject every undeclared identity change."""


# state.moves.verify  effect=read
def state_moves_verify(
    *,
    observed_after_path: Any = ...,
    output_path: str = ...,
    plan_path: str = ...,
) -> dict[str, Any]:
    """Verify native mirror readback retained stable identity, semantic payload and the declared target name/address."""
