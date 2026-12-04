"""Explicit process/endpoint identity; no Altium preferences or network mutations."""
from contextlib import contextmanager
from contextvars import ContextVar
import re


_selected: ContextVar[str | None] = ContextVar("etch_instance", default=None)


def validate_instance(value: str | None) -> str:
    if value in (None, "", "default"):
        return "default"
    if not isinstance(value, str) or not re.fullmatch(r"[a-z][a-z0-9-]{0,31}", value):
        raise ValueError("etch instance id must be default or a lowercase bounded slug, not a path")
    return value


def selected_instance() -> str | None:
    return _selected.get()


@contextmanager
def instance_context(value: str | None):
    token = _selected.set(validate_instance(value))
    try:
        yield
    finally:
        _selected.reset(token)
