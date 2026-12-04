"""Optional pre-rename user-data names from the private overlay.

The names live in ``<tree>/../etch-re-overlay/python/legacy_names.py`` next to ``etch-overlay.props`` (the same
discovery rule as EtchReOverlay.targets and :func:`etch_for_altium.etch_ops.re_overlay_root`). A public tree has
no overlay, so :func:`load` returns None and readers accept only current ``org.etch.*`` names.
``ETCH_RE_OVERLAY_DISCOVERY=0`` forces the public behaviour. ``ETCH_RE_OVERLAY_ROOT`` names the overlay folder
(``<root>/python/legacy_names.py``) for installs that are not a source checkout (pip/wheel/zip).
"""
from __future__ import annotations

import importlib.util
import os
import sys
from pathlib import Path
from types import ModuleType

MODULE = "etch_for_altium.legacy_names"


def overlay_file() -> Path:
    explicit = os.environ.get("ETCH_RE_OVERLAY_ROOT")
    if explicit:
        return Path(explicit) / "python" / "legacy_names.py"
    tree = Path(__file__).resolve().parents[2]   # tools/altium-automation (the etch tree)
    return tree.parent / "etch-re-overlay" / "python" / "legacy_names.py"


def load() -> ModuleType | None:
    if os.environ.get("ETCH_RE_OVERLAY_DISCOVERY") == "0":
        return None
    if MODULE in sys.modules:
        return sys.modules[MODULE]
    path = overlay_file()
    if not path.is_file():
        return None
    if not os.environ.get("ETCH_RE_OVERLAY_ROOT") and not (path.parents[2] / "etch-overlay.props").is_file():
        return None
    spec = importlib.util.spec_from_file_location(MODULE, path)
    if spec is None or spec.loader is None:  # pragma: no cover - defensive
        return None
    module = importlib.util.module_from_spec(spec)
    sys.modules[MODULE] = module
    try:
        spec.loader.exec_module(module)
    except BaseException:
        sys.modules.pop(MODULE, None)
        raise
    return module


def _alias(table: str, name: str) -> str | None:
    module = load()
    return (getattr(module, table, None) or {}).get(name) if module is not None else None


def env_value(env, name: str):
    """``env[name]``, else (overlay only) the pre-rename variable's value."""
    value = env.get(name)
    if not value:
        old = _alias("ENV_VARS", name)
        value = env.get(old) if old else None
    return value


def config_value(data, key: str, table: str = "CONFIG_KEYS"):
    """``data[key]``, else (overlay only) the pre-rename config/site key's value (``table="FIELD_KEYS"``: stored
    result/manifest fields such as a snapshot's drift list)."""
    value = data.get(key)
    if value is None:
        old = _alias(table, key)
        value = data.get(old) if old else None
    return value


def config_file_name(name: str) -> str | None:
    """The pre-rename default file name next to the config (overlay only), else None."""
    return _alias("CONFIG_FILES", name)
