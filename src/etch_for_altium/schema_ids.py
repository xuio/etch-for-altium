"""Schema identities of etch documents: current ``org.etch.*`` and (monorepo, legacy_names) the pre-rename ids.

Writers emit only current ids. Readers that check the schema of a persisted document (receipts, manifests,
snapshots, journals, state files) compare through :func:`matches` so documents written by earlier builds
stay readable. Mirrors ``Etch.SchemaIds`` in Etch.ProviderData.
"""

from __future__ import annotations

from .legacy_overlay import load as _load_legacy

_legacy = _load_legacy()   # monorepo overlay only; a public tree has no pre-rename names

CURRENT_ROOT = "org.etch."
# Longest prefix first; empty in the public package.
LEGACY_PREFIXES: tuple[str, ...] = tuple(getattr(_legacy, "SCHEMA_PREFIXES", ()))
_LEGACY_ROOT: str | None = getattr(_legacy, "SCHEMA_ROOT", None)


def is_legacy(schema: object) -> bool:
    return isinstance(schema, str) and _LEGACY_ROOT is not None and schema.startswith(_LEGACY_ROOT)


def canonical(schema: object) -> object:
    """Current id for a legacy schema id; anything else unchanged."""
    if not is_legacy(schema):
        return schema
    for prefix in LEGACY_PREFIXES:
        if schema.startswith(prefix):  # type: ignore[union-attr]
            return CURRENT_ROOT + schema[len(prefix):]  # type: ignore[index]
    return schema


def matches(actual: object, expected: str) -> bool:
    """True when ``actual`` is ``expected`` or a legacy id of it."""
    return isinstance(actual, str) and canonical(actual) == canonical(expected)


def legacy_ids(current: str) -> tuple[str, ...]:
    """Legacy spellings of a current id (for schema enums and listings)."""
    if not current.startswith(CURRENT_ROOT):
        return ()
    tail = current[len(CURRENT_ROOT):]
    return tuple(prefix + tail for prefix in LEGACY_PREFIXES)
