"""etch API stubs, family connectivity (1 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# pcb.eco.describe  effect=read
def pcb_eco_describe(
    *,
    expected_pcb_sha256: str,
    expected_project_sha256: str,
    pcb_path: str,
    project_path: str,
    report_path: str = ...,
) -> dict[str, Any]:
    """Describe Altium native comparator changes with stable IDs, decoded descriptors and preserved native report evidence."""
