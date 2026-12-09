"""etch API stubs, family vcs (9 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# vcs.commit  effect=write-design
def vcs_commit(*, message: str, files: list[str] = ..., project_path: str = ..., stage: bool = True) -> dict[str, Any]:
    """Commit selected project files through Altium's typed native VCS project API."""


# vcs.initialize  effect=write-design
def vcs_initialize(
    *,
    files: list[str] = ...,
    initial_commit_message: str = ...,
    project_path: str = ...,
    repository_path: str = ...,
) -> dict[str, Any]:
    """Create and associate a project-local repository through Altium's native Git provider."""


# vcs.inspect  effect=read
def vcs_inspect(*, artifact_path: str = ..., files: list[str] = ..., project_path: str = ...) -> dict[str, Any]:
    """Inspect the project association, Git revision/ahead/behind state, and per-file status through typed native VCS APIs."""


# vcs.push  effect=write-host
def vcs_push(*, project_path: str = ...) -> dict[str, Any]:
    """Push the linked Git project through Altium's typed native Git VCS API; requires a configured upstream (SSH/HTTPS, or..."""


# vcs.refs.apply  effect=write-host
def vcs_refs_apply(
    *,
    expected_plan_hash: str,
    message: str = ...,
    name: str = ...,
    operation: str = ...,
    project_path: str = ...,
    remote: str = ...,
    start_point: str = ...,
    target: str = ...,
) -> dict[str, Any]:
    """Apply a reviewed vcs.refs.plan with the installed Git CLI (non-interactive, credentials redacted); switch and pull..."""


# vcs.refs.plan  effect=read
def vcs_refs_plan(
    *,
    message: str = ...,
    name: str = ...,
    operation: str = ...,
    project_path: str = ...,
    remote: str = ...,
    start_point: str = ...,
    target: str = ...,
) -> dict[str, Any]:
    """Plan a hash-bound branch create/switch/delete, tag create (annotated with a message, lightweight without)/delete..."""


# vcs.revert  effect=write-design
def vcs_revert(*, files: list[str] = ..., project_path: str = ...) -> dict[str, Any]:
    """Revert selected project files through Altium's typed native VCS project API."""


# vcs.stage  effect=write-design
def vcs_stage(*, comment: str = ..., files: list[str] = ..., project_path: str = ...) -> dict[str, Any]:
    """Add project files through Altium's typed native VCS project API."""


# vcs.update  effect=write-design
def vcs_update(*, files: list[str] = ..., project_path: str = ..., recurse: bool = True) -> dict[str, Any]:
    """Update selected project files through Altium's typed native VCS project API; requires a configured upstream."""
