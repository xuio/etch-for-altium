from __future__ import annotations

"""Canonical Symbol IR to promoted managed AD26 SchLib operations."""

from typing import Any
import hashlib

from .library_ir import validate_symbol
from .native_units import mil_to_coord
from .symbol_style import anchors_for_ir, anchors_internal


ELECTRICAL = {"input": 0, "bidirectional": 1, "io": 1, "output": 2,
              "open-collector": 3, "passive": 4, "high-impedance": 5,
              "open-emitter": 6, "power": 7}
# Altium TSize: Smallest 0, Small 1, Medium 2, Large 3 (library_form uses the same numbers).
LINE_WIDTH = {"smallest": 0, "small": 1, "medium": 2, "large": 3}


def mil(value: int) -> int:
    return mil_to_coord(value)


def point(value: list[int]) -> list[int]:
    if not isinstance(value, list) or len(value) != 2:
        raise ValueError("point must contain two integer mil values")
    return [mil(value[0]), mil(value[1])]


def color(value: str) -> int:
    if not isinstance(value, str) or len(value) != 7 or not value.startswith("#"):
        raise ValueError(f"invalid RGB color: {value!r}")
    red, green, blue = int(value[1:3], 16), int(value[3:5], 16), int(value[5:7], 16)
    return (blue << 16) | (green << 8) | red


def _uid(scope: str, *values: object) -> str:
    """Create an AD-stable eight-hex ID without prefix-truncation collisions."""
    payload = "\n".join((scope, *(str(value) for value in values))).encode()
    return hashlib.sha256(payload).hexdigest()[:8].upper()


# Altium stores parameter text in navy (#000080, BGR 0x800000); the host read-back compares it (F14).
PARAMETER_COLOR = 0x800000


def _pin(pin: dict, *, show_labels: bool = True) -> dict:
    # Symbol IR `at_mil` is where the pin meets the body. Altium stores a pin by that body-side Location
    # and an outward orientation (left 180 = 2, right 0 = 0); the electrical end is Location + length (F15).
    length = int(pin["length_mil"]); at = point(pin["at_mil"])
    if pin["side"] == "left": orientation = 2
    elif pin["side"] == "right": orientation = 0
    else: raise ValueError("managed Symbol IR writer supports left/right pins only")
    electrical = ELECTRICAL.get(pin["electrical_type"])
    if electrical is None: raise ValueError(f"unsupported electrical type: {pin['electrical_type']}")
    result = {"kind": "pin", "unique_id": _uid("pin", pin["id"]), "part": pin["part_id"],
            "display_mode": 0, "at_internal": at, "name": pin["name"],
            "designator": str(pin["designator"]), "orientation": orientation,
            "electrical": electrical, "length_internal": mil(length),
            "show_name": show_labels, "show_designator": show_labels,
            "hidden": bool(pin.get("hidden", False)), "color": 0}
    # Altium reads an empty pin description back as null: only send a real one (F14).
    description = str(pin.get("interface") or pin.get("signal_role") or "")
    if description: result["description"] = description
    for field in ("swap_id_part", "swap_id_pin", "swap_id_part_pin", "swap_id_pair"):
        if pin.get(field) is not None:
            result[field] = str(pin[field])
    return result


def _graphic(item: dict) -> dict:
    common: dict[str, Any] = {"unique_id": _uid("graphic", item["id"]),
                              "part": int(item["part_id"]), "display_mode": 0,
                              "line_width": LINE_WIDTH.get(item.get("line_width", "smallest"), 0)}
    kind = item["type"]
    if kind == "rectangle":
        bounds = item["bounds_mil"]
        return {**common, "kind": "rectangle", "at_internal": point(bounds[:2]),
                "corner_internal": point(bounds[2:]), "color": color(item["line_color"]),
                "area_color": color(item["fill_color"]), "solid": bool(item.get("solid", False))}
    if kind == "line":
        points = item["points_mil"]
        if len(points) == 2:
            return {**common, "kind": "line", "at_internal": point(points[0]),
                    "corner_internal": point(points[1]), "color": color(item["color"])}
        # Altium persists SchPolyline solid=true; the host rejects a polyline without it.
        return {**common, "kind": "polyline", "solid": True,
                "vertices_internal": [point(value) for value in points], "color": color(item["color"])}
    raise ValueError(f"managed SchLib writer does not promote graphic type: {kind}")


def symbol_ir_to_managed_operation(document: dict, *, action: str = "create") -> dict:
    validation = validate_symbol(document)
    if not validation["valid"]:
        errors = [item for item in validation["issues"] if item["severity"] == "error"]
        raise ValueError(f"invalid Symbol IR: {errors}")
    if action not in {"create", "update", "delete"}: raise ValueError("action must be create, update, or delete")
    if action == "delete": return {"action": action, "name": document["name"]}
    glyph = document.get("symbol_kind") == "passive-glyph"
    # Designator and Comment at the fixed house anchors (docs/SYMBOL-STYLE.md), never auto-positioned.
    primitives = [{**item, "unique_id": _uid(item["kind"], document["name"])}
                  for item in anchors_internal(anchors_for_ir(document))]
    primitives += [_graphic(item) for item in document.get("graphics", [])]
    for pin in document["pins"]:
        primitives.append(_pin(pin, show_labels=not glyph))
        primitives.append({"kind": "parameter", "unique_id": _uid("pin-original-name", pin["id"]),
                           "part": pin["part_id"], "display_mode": 0,
                           "name": f"PIN_{pin['designator']}_ORIGINAL_NAME",
                           "value": pin["original_name"], "show_name": False, "hidden": True,
                           "color": PARAMETER_COLOR})
    for name, value in sorted(document.get("parameters", {}).items()):
        primitives.append({"kind": "parameter", "unique_id": _uid("component-parameter", name),
                           "part": 1, "display_mode": 0, "name": name,
                           "value": str(value), "show_name": False, "hidden": True, "color": PARAMETER_COLOR})
    return {"action": action, "name": document["name"],
            "description": document.get("description", ""),
            "part_count": len(document["parts"]), "display_mode_count": 1,
            "show_hidden_pins": False, "primitives": primitives}


def managed_symbol_request(path: str, expected_sha256: str, documents: list[dict], *,
                           action: str = "create", allow_delete: bool = False) -> dict:
    if not documents: raise ValueError("documents must not be empty")
    return {"path": path, "expected_sha256": expected_sha256,
            "operations": _linted([symbol_ir_to_managed_operation(item, action=action) for item in documents]),
            "allow_delete": allow_delete}


def _linted(operations: list[dict]) -> list[dict]:
    """Refuse a request whose symbols break the drawing rules (docs/SYMBOL-STYLE.md)."""
    from .symbol_lint import format_findings, lint_managed_operations
    report = lint_managed_operations(operations)
    if report["errors"]:
        raise ValueError("symbol style lint failed:\n" + "\n".join(format_findings(report)))
    return operations
