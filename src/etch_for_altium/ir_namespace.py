from __future__ import annotations

"""Lossless IR schema-namespace rewrite: the pre-rename IR prefix (legacy_names, monorepo only) → org.etch.*."""

from copy import deepcopy
from typing import Any


from .legacy_overlay import load as _load_legacy

_legacy = _load_legacy()   # monorepo overlay only; a public tree has no pre-rename names

LEGACY_PREFIX: str | None = getattr(_legacy, "IR_NAMESPACE_PREFIX", None)
CURRENT_PREFIX = "org.etch."
STEP_ID: str = getattr(_legacy, "IR_NAMESPACE_STEP_ID", None) or "ir-namespace-legacy-to-org.etch"


def is_legacy(schema: str | None) -> bool:
    return isinstance(schema, str) and LEGACY_PREFIX is not None and schema.startswith(LEGACY_PREFIX)


def is_current(schema: str | None) -> bool:
    return isinstance(schema, str) and schema.startswith(CURRENT_PREFIX)


def rewrite_id(schema: str) -> str:
    if is_current(schema):
        return schema
    if not is_legacy(schema):
        raise ValueError(f"unsupported IR schema namespace: {schema}")
    return CURRENT_PREFIX + schema[len(LEGACY_PREFIX or ""):]


def matches(actual: str | None, expected_current: str) -> bool:
    if actual is None:
        return False
    return actual == expected_current or (is_legacy(actual) and rewrite_id(actual) == expected_current)


def canonical_id(schema: object) -> object:
    """Map a legacy schema identity to the current namespace; leave anything else unchanged."""
    if isinstance(schema, str) and is_legacy(schema):
        return rewrite_id(schema)
    return schema


def rewrite(node: Any) -> tuple[Any, int]:
    """Rewrite schema identity strings. Returns (value, rewrite_count)."""
    if isinstance(node, dict):
        count = 0
        result = {}
        for key, value in node.items():
            if key == "schema" and is_legacy(value):
                result[key] = rewrite_id(value)
                count += 1
            else:
                rewritten, nested = rewrite(value)
                result[key] = rewritten
                count += nested
        return result, count
    if isinstance(node, list):
        count = 0
        items = []
        for item in node:
            rewritten, nested = rewrite(item)
            items.append(rewritten)
            count += nested
        return items, count
    return node, 0


def rewrite_clone(document: dict) -> tuple[dict, int]:
    result, count = rewrite(deepcopy(document))
    if not isinstance(result, dict):
        raise TypeError("IR document must be an object")
    return result, count
