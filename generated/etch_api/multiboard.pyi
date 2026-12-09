"""etch API stubs, family multiboard (1 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# multiboard.native_types  effect=read
def multiboard_native_types(**extra: Any) -> dict[str, Any]:
    """List types and methods of the loaded SystemDesign assemblies by name pattern, to locate native multi-board operations."""
