from __future__ import annotations

"""Project-policy defaults. New sheets take paper size from policy, never Altium's 60-inch custom workspace."""

from pathlib import Path
from typing import Any

from .schematic_state import load

SCHEMA = "org.etch.project-policy"
VERSION = "1.0.0"
DEFAULT_PATH = Path(__file__).resolve().parents[2] / "fixtures" / "etch-project-policy.default.json"
DEFAULT_SHEET_STYLE = "A4"
DEFAULT_SHEET_ORIENTATION = "landscape"


def load_policy(path: str | Path | None = None) -> dict[str, Any]:
    document = load(path or DEFAULT_PATH)
    if document.get("schema") != SCHEMA:
        raise ValueError(f"policy schema must be {SCHEMA}")
    if document.get("version") != VERSION:
        raise ValueError(f"policy version must be {VERSION}")
    return document


def sheet_format(policy: dict[str, Any] | None = None, overrides: dict[str, Any] | None = None) -> dict[str, Any]:
    source = policy if policy is not None else load_policy()
    extra = overrides or {}
    style = str(extra.get("sheet_style") or source.get("sheet_style") or DEFAULT_SHEET_STYLE)
    orientation = str(extra.get("orientation") or extra.get("sheet_orientation") or source.get("sheet_orientation") or DEFAULT_SHEET_ORIENTATION)
    use_custom = bool(extra["use_custom"] if "use_custom" in extra else extra["use_custom_sheet"] if "use_custom_sheet" in extra else source.get("use_custom_sheet") or style.casefold() == "custom")
    if style.casefold() == "custom" and not use_custom:
        raise ValueError("style=custom requires use_custom_sheet")
    if use_custom and style.casefold() != "custom":
        raise ValueError("use_custom_sheet requires style=custom")
    result: dict[str, Any] = {
        "style": style if style.casefold() != "custom" else "custom",
        "orientation": orientation.casefold(),
        "use_custom": use_custom,
    }
    if use_custom:
        width = extra.get("custom_width_nm") or source.get("custom_width_nm")
        height = extra.get("custom_height_nm") or source.get("custom_height_nm")
        if not width or not height:
            raise ValueError("custom sheets require custom_width_nm and custom_height_nm")
        result["custom_width_nm"] = int(width)
        result["custom_height_nm"] = int(height)
    return result


def set_sheet_params(path: str, expected_sha256: str, policy: dict[str, Any] | None = None, overrides: dict[str, Any] | None = None) -> dict[str, Any]:
    fmt = sheet_format(policy, overrides)
    params = {
        "path": path,
        "expected_sha256": expected_sha256,
        "style": fmt["style"],
        "orientation": fmt["orientation"],
        "use_custom": fmt["use_custom"],
    }
    if fmt["use_custom"]:
        params["custom_width_nm"] = fmt["custom_width_nm"]
        params["custom_height_nm"] = fmt["custom_height_nm"]
    return params
