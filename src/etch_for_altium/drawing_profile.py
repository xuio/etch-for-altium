"""Drawing profiles: one versioned JSON document holds every drawing rule (docs/DRAWING-PROFILE.md).

The symbol builder, the symbol lint, the sheet lint and the footprint checks read their numbers, colours and
placement policies from the active profile instead of module constants. A profile may ``extends`` a built-in
profile (by name) or another profile file (path relative to the extending file); objects merge key by key, any
other value (lists included) replaces the inherited one. ``exceptions`` accumulate along the chain and each
one must say why: ``{target, rule, value, reason}``. The profile hash (sha256 of the resolved document) goes
into lint reports and receipts, so a rule change is visible in review.

Selection: an explicit path or built-in name (``--drawing-profile``), else ``.etch/profile.json`` in the
working directory or one of its parents, else the built-in ``etch-default``. Library scripts that never call
:func:`activate` get ``ETCH_DRAWING_PROFILE`` (name or path) when it is set, else the default.
"""

from __future__ import annotations

import copy
import hashlib
import json
import os
from pathlib import Path
from typing import Any

SCHEMA = "org.etch.drawing-profile"
VERSION = "1.0.0"
DEFAULT = "etch-default"
PROJECT_FILE = Path(".etch") / "profile.json"
SECTIONS = ("symbol", "sheet", "footprint", "model3d", "naming", "clone_import", "board", "placement", "gates")
_BUILTIN_DIR = Path(__file__).resolve().parent / "profiles"
_MAX_DEPTH = 8


class ProfileError(ValueError):
    """A drawing profile that cannot be loaded (bad schema, missing parent, exception without a reason)."""


def builtin_names() -> list[str]:
    return sorted(path.stem for path in _BUILTIN_DIR.glob("*.json"))


def _merge(base: Any, over: Any) -> Any:
    if isinstance(base, dict) and isinstance(over, dict):
        out = dict(base)
        for key, value in over.items():
            out[key] = _merge(base[key], value) if key in base else copy.deepcopy(value)
        return out
    return copy.deepcopy(over)


def _check_exceptions(items: Any, where: str) -> list[dict]:
    if items is None:
        return []
    if not isinstance(items, list):
        raise ProfileError(f"{where}: exceptions must be a list")
    for index, item in enumerate(items):
        if not isinstance(item, dict):
            raise ProfileError(f"{where}: exception {index} must be an object")
        for key in ("target", "rule", "reason"):
            if not str(item.get(key) or "").strip():
                raise ProfileError(f"{where}: exception {index} ({item.get('target')} / {item.get('rule')}) has no {key}; "
                                   "every exception states its target, rule and reason")
        if "value" not in item:
            raise ProfileError(f"{where}: exception {index} ({item['target']} / {item['rule']}) has no value")
    return list(items)


def _read(source: str | Path, base_dir: Path | None) -> tuple[dict, str, Path | None]:
    text = str(source)
    if text in builtin_names():
        path = _BUILTIN_DIR / f"{text}.json"
        return json.loads(path.read_text(encoding="utf-8")), text, None
    path = Path(text)
    if not path.is_absolute() and base_dir is not None:
        path = base_dir / path
    if not path.is_file():
        raise ProfileError(f"drawing profile {text!r} is neither a built-in ({', '.join(builtin_names())}) nor a file")
    try:
        document = json.loads(path.read_text(encoding="utf-8-sig"))
    except json.JSONDecodeError as error:
        raise ProfileError(f"{path}: not JSON ({error})") from error
    return document, str(path), path.parent


def _resolve(source: str | Path, base_dir: Path | None, depth: int, chain: list[str]) -> dict:
    if depth > _MAX_DEPTH:
        raise ProfileError(f"drawing profile chain too deep: {' -> '.join(chain)}")
    document, label, directory = _read(source, base_dir)
    if not isinstance(document, dict) or document.get("schema") != SCHEMA:
        raise ProfileError(f"{label}: schema must be {SCHEMA!r}")
    major = str(document.get("version", "")).split(".")[0]
    if major != VERSION.split(".")[0]:
        raise ProfileError(f"{label}: version {document.get('version')!r} is not {VERSION.split('.')[0]}.x")
    if label in chain:
        raise ProfileError(f"drawing profile cycle: {' -> '.join(chain + [label])}")
    own_exceptions = _check_exceptions(document.get("exceptions"), label)
    parent = document.get("extends")
    if parent:
        base = _resolve(parent, directory, depth + 1, chain + [label])
        merged = _merge({k: v for k, v in base.items() if k not in ("exceptions", "extends")},
                        {k: v for k, v in document.items() if k not in ("exceptions", "extends")})
        merged["exceptions"] = base.get("exceptions", []) + own_exceptions
        merged["extends_chain"] = base.get("extends_chain", []) + [base["name"]]
    else:
        merged = copy.deepcopy(document)
        merged["exceptions"] = own_exceptions
        merged["extends_chain"] = []
    merged.pop("extends", None)
    if not merged.get("name"):
        raise ProfileError(f"{label}: a drawing profile needs a name")
    return merged


def profile_hash(resolved: dict) -> str:
    body = {k: v for k, v in resolved.items() if k not in ("source", "hash")}
    return hashlib.sha256(json.dumps(body, sort_keys=True, separators=(",", ":")).encode("utf-8")).hexdigest()


class DrawingProfile:
    """A resolved drawing profile with dotted-path access (``profile.get("symbol.body.maximum_width_mil")``)."""

    def __init__(self, data: dict, source: str):
        self.data = data
        self.source = source
        self.name = str(data["name"])
        self.hash = profile_hash(data)

    def get(self, dotted: str, default: Any = KeyError) -> Any:
        value: Any = self.data
        for key in dotted.split("."):
            if isinstance(value, dict) and key in value:
                value = value[key]
            elif default is KeyError:
                raise ProfileError(f"drawing profile {self.name}: missing rule {dotted}")
            else:
                return default
        return value

    def exceptions_for(self, target: str, rule: str | None = None) -> list[dict]:
        return [item for item in self.data.get("exceptions", [])
                if item["target"] == target and (rule is None or item["rule"] == rule)]

    def exception_value(self, target: str, rule: str, default: Any = None) -> Any:
        found = self.exceptions_for(target, rule)
        return found[-1]["value"] if found else default

    def identity(self) -> dict:
        return {"name": self.name, "hash": self.hash, "source": self.source,
                "extends": list(self.data.get("extends_chain", []))}


def load(source: str | Path | None = None, *, start: Path | None = None) -> DrawingProfile:
    """Resolve the active profile: explicit source, else the project's ``.etch/profile.json``, else the default."""
    if source is None:
        found = find_project_profile(start or Path.cwd())
        source = found if found is not None else DEFAULT
    resolved = _resolve(source, None, 0, [])
    return DrawingProfile(resolved, str(source))


def find_project_profile(start: Path) -> Path | None:
    here = start.resolve()
    for directory in (here, *here.parents):
        candidate = directory / PROJECT_FILE
        if candidate.is_file():
            return candidate
    return None


_ACTIVE: DrawingProfile | None = None


def active() -> DrawingProfile:
    """The process-wide profile: ``ETCH_DRAWING_PROFILE`` or the built-in default until :func:`activate` is called."""
    global _ACTIVE
    if _ACTIVE is None:
        _ACTIVE = load(os.environ.get("ETCH_DRAWING_PROFILE") or DEFAULT)
    return _ACTIVE


def activate(source: str | Path | DrawingProfile | None = None, *, start: Path | None = None) -> DrawingProfile:
    """Make a profile the active one (``None`` = project file or default) and return it."""
    global _ACTIVE
    _ACTIVE = source if isinstance(source, DrawingProfile) else load(source, start=start)
    return _ACTIVE


def leaf_keys(value: Any, prefix: str = "") -> list[str]:
    """Every dotted leaf path of a profile section (used by the coverage check in the docs test)."""
    if isinstance(value, dict) and value:
        out: list[str] = []
        for key, item in value.items():
            out += leaf_keys(item, f"{prefix}.{key}" if prefix else key)
        return out
    return [prefix]


# H188: actions that create or place PCB components, and the parameter that carries the designator default.
DESIGNATOR_DEFAULT_SITES = {"pcb.eco_from_schematic": "show_designators",
                            "design.snippet.place.apply": "show_designators",
                            "pcb.room.apply": "show_designators", "pcb.room.verify": "show_designators"}


def designator_visible(profile: DrawingProfile | None = None) -> bool:
    """H188: whether etch shows the designator of a PCB component it creates (``board.designator.visible``; false when absent)."""
    value = (profile or active()).get("board.designator.visible", False)
    if not isinstance(value, bool):
        raise ProfileError(f"drawing profile {(profile or active()).name}: board.designator.visible must be true or false")
    return value


def designator_defaults(action: str, params: dict | None, profile: DrawingProfile | None = None) -> tuple[dict | None, dict | None]:
    """Fill the creation-site designator parameter from the profile when the call does not set it.

    Returns ``(params, identity)``; ``identity`` ({name, hash}) is ``None`` when the call set the parameter itself
    or the action is not a creation site (precedence: per-call param > profile > false). ``pcb.silkscreen.apply``
    is not a site: without ``designator_visibility`` it changes no visibility."""
    key = DESIGNATOR_DEFAULT_SITES.get(action)
    if key is None or (params is not None and key in params):
        return params, None
    used = profile or active()
    return {**(params or {}), key: designator_visible(used)}, {"name": used.name, "hash": used.hash}


def designator_auto(profile: DrawingProfile | None = None) -> dict:
    """The ``auto`` object of pcb.silkscreen.plan/apply from ``board.designator`` (mm in the profile, nm on the wire)."""
    profile = profile or active()
    rule = profile.get("board.designator")
    nm = lambda key: round(float(rule[key]) * 1_000_000)  # noqa: E731
    return {"text_height_nm": nm("text_height_mm"), "stroke_width_nm": nm("stroke_width_mm"),
            "rotations_deg": list(rule["rotations_deg"]), "positions": list(rule["positions"]),
            "courtyard_gap_nm": nm("courtyard_gap_mm"), "silk_to_silk_nm": nm("silk_to_silk_mm"),
            "silk_to_mask_nm": nm("silk_to_mask_mm"), "board_edge_nm": nm("board_edge_mm"),
            "inside_body_fallback": bool(rule["inside_body_fallback"]), "use_board_rules": bool(rule["use_board_rules"])}
