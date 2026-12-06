from __future__ import annotations

"""IR schema namespace: etch reads only ``org.etch.*``. Mirrors ``Etch.ProviderData.IrNamespace``.

The registered namespace migration step keeps its persisted id and rewrites nothing.
"""

from copy import deepcopy
from typing import Any

CURRENT_PREFIX = "org.etch."
STEP_ID = "ir-namespace-legacy-to-org.etch"


def is_current(schema: str | None) -> bool:
    return isinstance(schema, str) and schema.startswith(CURRENT_PREFIX)


def rewrite_id(schema: str) -> str:
    if is_current(schema):
        return schema
    raise ValueError(f"unsupported IR schema namespace: {schema}")


def matches(actual: str | None, expected_current: str) -> bool:
    return actual is not None and actual == expected_current


def canonical_id(schema: object) -> object:
    """The schema identity as written (only ``org.etch.*`` ids are read)."""
    return schema


def rewrite(node: Any) -> tuple[Any, int]:
    """Schema ids rewritten: none. Returns (value, 0)."""
    return node, 0


def rewrite_clone(document: dict) -> tuple[dict, int]:
    if not isinstance(document, dict):
        raise TypeError("IR document must be an object")
    return deepcopy(document), 0
