"""Altium preferences: `etch settings get|set` over `altium.settings.get|apply`.

The host reads and writes only a reviewed catalog through public typed interfaces
(Advanced Settings, PCB editor options, schematic preferences). Every change carries the
value it expects to replace, so a preference edited in the GUI meanwhile fails as stale
instead of being overwritten. Altium writes preferences to disk when it exits normally.
"""

from __future__ import annotations

from typing import Any

SECTIONS = ("advanced", "pcb_editor", "sch_editor")


def get(bridge: Any, *, engine_only: bool = False) -> dict:
    return bridge.call("altium.settings.get", {"engine_only": True} if engine_only else {})


def _parse_value(text: str, kind: str, name: str) -> bool | int | float:
    lowered = text.strip().lower()
    if kind == "bool":
        if lowered in {"true", "1", "on", "yes"}:
            return True
        if lowered in {"false", "0", "off", "no"}:
            return False
    elif kind == "int":
        try:
            return int(text, 10)
        except ValueError:
            pass
    elif kind == "double":
        try:
            value = float(text)
        except ValueError:
            value = float("nan")
        if value == value and value not in (float("inf"), float("-inf")):
            return value
    raise ValueError(f"{name} expects a {kind} value, got {text!r}")


def plan(census: dict, assignments: list[str]) -> list[dict]:
    """Turn ``[section/]key=value`` assignments into apply changes bound to the census values."""
    rows = {(row["section"], row["key"]): row for row in census["settings"]}
    changes = []
    for assignment in assignments:
        name, separator, text = assignment.partition("=")
        if not separator or not name:
            raise ValueError(f"expected [section/]key=value, got {assignment!r}")
        section, _, key = name.rpartition("/") if "/" in name and name.split("/", 1)[0] in SECTIONS else ("", "", name)
        matches = [row for (row_section, row_key), row in rows.items() if row_key == key and (not section or row_section == section)]
        if not matches:
            raise ValueError(f"{name} is not a reviewed setting on this host")
        if len(matches) > 1:
            raise ValueError(f"{key} exists in several sections; prefix it with one of {', '.join(sorted(row['section'] for row in matches))}/")
        row = matches[0]
        if not row["writable"]:
            raise ValueError(f"{row['section']}/{key} has no public setter")
        target = _parse_value(text, row["type"], key)
        if target != row["value"]:
            changes.append({"section": row["section"], "key": key, "from": row["value"], "to": target})
    return changes


def apply(bridge: Any, changes: list[dict]) -> dict:
    if not changes:
        return {"status": "unchanged", "changes": []}
    return bridge.call("altium.settings.apply", {"changes": changes})


def format_census(census: dict, *, keys: list[str] | None = None) -> list[str]:
    wanted = set(keys or [])
    lines = [f"Altium {census['altium_version']}  fingerprint {census['fingerprint'][:19]}…  engine {census['engine_fingerprint'][:19]}…"]
    for row in sorted(census["settings"], key=lambda value: (value["section"], value["key"])):
        if wanted and row["key"] not in wanted:
            continue
        flags = "".join(flag for flag, on in (("B", row.get("beta")), ("w", row["writable"])) if on)
        default = "" if row.get("default_value") is None or row["default_value"] == row["value"] else f"  (default {row['default_value']})"
        lines.append(f"{row['section']:<11} {row['key']:<52} {str(row['value']):<8}{flags:>3}{default}")
    return lines


def format_changes(changes: list[dict]) -> list[str]:
    return [f"{change['section']}/{change['key']}: {change['from']} -> {change['to']}" for change in changes] or ["no changes"]
