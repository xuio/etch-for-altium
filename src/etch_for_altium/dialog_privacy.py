"""Keep native window text out of what the client prints, stores and forwards.

The host reports a dialog by its structure only (form class, a redacted title, button captions and counts).
Hosts older than that returned an unknown dialog's whole capture: every control text and UI Automation name,
which for a Windows file dialog includes the quick-access folder list. :func:`scrub` reduces such a capture to
the same structural summary before a job record or an error reaches the terminal, a receipt or an evidence file.
"""
from __future__ import annotations

import re
from typing import Any

REDACTED = "<redacted>"
_MAX_TEXT = 120
# Same rules as the host's DialogPrivacy.PublicText: drive/UNC paths to the end of the line, tokens with a
# backslash or a leading slash, and file names with an extension. Plain labels ("Import/Export") stay.
_PATH = re.compile(r'(?:[A-Za-z]:[\\/]|\\\\)[^"<>|\r\n]*|[^\s"<>|]*\\[^\s"<>|]*|(?<!\S)/[^\s"<>|]+')
_FILE = re.compile(r'[^\s\\/:*?"<>|()\[\]]+\.[A-Za-z][A-Za-z0-9]{1,7}\b')
_WITHHELD = "displayed text, edit values, list/tree rows and paths are not reported"


def public_text(value: Any) -> str:
    """A caption or title with paths and file names replaced and the length capped."""
    if not isinstance(value, str) or not value:
        return ""
    text = _FILE.sub(REDACTED, _PATH.sub(REDACTED, value))
    text = re.sub(r"\s+", " ", text).strip()
    return text if len(text) <= _MAX_TEXT else text[:_MAX_TEXT] + "…"


def _is_capture(value: dict) -> bool:
    """A raw window capture: a form class plus its control and/or UI Automation lists."""
    has_class = isinstance(value.get("className"), str) or isinstance(value.get("class_name"), str)
    lists = ("controls", "automationElements", "automation_elements")
    return has_class and any(isinstance(value.get(key), list) for key in lists)


def _is_button(class_name: str) -> bool:
    return "button" in class_name.lower() or "Btn" in class_name


def _summary(capture: dict) -> dict:
    controls = capture.get("controls") if isinstance(capture.get("controls"), list) else []
    automation = capture.get("automationElements", capture.get("automation_elements"))
    automation = automation if isinstance(automation, list) else []
    buttons = sorted({public_text(item.get("text")) for item in controls
                      if isinstance(item, dict) and _is_button(str(item.get("className") or item.get("class_name") or ""))
                      and item.get("text")})
    return {
        "dialog_class": capture.get("className", capture.get("class_name")),
        "dialog_title": public_text(capture.get("title")),
        "buttons": buttons,
        "control_count": len(controls),
        "automation_element_count": len(automation),
        "text_withheld": _WITHHELD,
    }


def _native_text_summary(value: dict) -> dict:
    elements = value.get("elements")
    return {"status": value.get("status"), "element_count": len(elements) if isinstance(elements, list) else 0,
            "withheld": "the text itself stays on the host"}


def scrub(value: Any) -> Any:
    """Return ``value`` with every raw window capture replaced by its structural summary (new objects; the
    input is not modified). Anything that is not a capture passes through unchanged."""
    if isinstance(value, list):
        return [scrub(item) for item in value]
    if not isinstance(value, dict):
        return value
    if _is_capture(value):
        return _summary(value)
    out = {}
    for key, item in value.items():
        if key == "native_text" and isinstance(item, dict) and isinstance(item.get("elements"), list):
            out[key] = _native_text_summary(item)
        else:
            out[key] = scrub(item)
    return out
