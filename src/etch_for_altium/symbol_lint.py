"""Executable symbol style lint (docs/SYMBOL-STYLE.md).

Works on full-form SchLib primitives (Altium internal units, integer enums and BGR colour integers): a
library bundle read back with ``etch pull``, a desired bundle, or a managed SchLib write request. Each
finding carries a rule id; :func:`lint_bundle` covers every symbol of a bundle.
"""

from __future__ import annotations

import math
import re
from typing import Any, Iterable

from . import symbol_style as style

MIL = 10_000
DIRECTION = {0: (1, 0), 1: (0, 1), 2: (-1, 0), 3: (0, -1)}
GROUND = re.compile(r"^(A|D|P|S)?(GND|VSS|VEE|DAP|SHIELD|SH|CHASSIS|EP)(\b|_|$)")
SUPPLY = re.compile(r"^(\+?\d+V\d*|V(CC|DD|IN|BUS|BAT|REF|IO|DDQ|SYS|PP|S|CORE)|AVDD|DVDD|PVDD|IOVDD)")
LAST = re.compile(r"^(DAP|SHIELD|SH|CHASSIS)\b")


def _rgb(value: Any) -> str:
    if isinstance(value, str): return value.upper()
    value = int(value or 0)
    return f"#{value & 0xFF:02X}{(value >> 8) & 0xFF:02X}{(value >> 16) & 0xFF:02X}"


def _mil(value: int) -> float:
    return value / MIL


def _pt(value: list[int]) -> tuple[float, float]:
    return _mil(value[0]), _mil(value[1])


def _plain(name: str) -> str:
    return name.replace("\\", "")


def _segments(item: dict) -> list[tuple[tuple[float, float], tuple[float, float]]]:
    kind = item.get("kind")
    if kind == "line": return [(_pt(item["at_internal"]), _pt(item["corner_internal"]))]
    if kind in ("polyline", "polygon"):
        points = [_pt(p) for p in item.get("vertices_internal", [])]
        return list(zip(points, points[1:]))
    if kind == "rectangle":
        (x1, y1), (x2, y2) = _pt(item["at_internal"]), _pt(item["corner_internal"])
        corners = [(x1, y1), (x2, y1), (x2, y2), (x1, y2), (x1, y1)]
        return list(zip(corners, corners[1:]))
    return []


def _distance(p: tuple[float, float], seg: tuple[tuple[float, float], tuple[float, float]]) -> float:
    (x1, y1), (x2, y2) = seg
    dx, dy = x2 - x1, y2 - y1
    t = 0.0 if dx == dy == 0 else max(0.0, min(1.0, ((p[0] - x1) * dx + (p[1] - y1) * dy) / (dx * dx + dy * dy)))
    return math.hypot(p[0] - (x1 + t * dx), p[1] - (y1 + t * dy))


def _role(pin: dict) -> str:
    name = _plain(str(pin.get("name", ""))).upper()
    if GROUND.match(name): return "ground"
    if SUPPLY.match(name) and int(pin.get("electrical", 4)) == 7: return "supply"
    return "signal"


def lint_symbol(name: str, primitives: list[dict]) -> list[dict]:
    """Findings for one symbol given its full-form primitives."""
    issues: list[dict] = []

    def issue(rule: str, message: str, severity: str = "error") -> None:
        issues.append({"symbol": name, "rule": rule, "severity": severity, "message": message})

    if not any(p.get("kind") not in ("designator", "parameter") for p in primitives):
        issue("L-EMPTY", "symbol has no pins or graphics (a placeholder?)", "warning")
        return issues
    designators = [p for p in primitives if p.get("kind") == "designator"]
    prefix = re.sub(r"[?\d]+$", "", str(designators[0].get("value", ""))) if designators else ""
    if not designators:
        issue("L-DESIGNATOR", "no designator primitive")
    for item in designators:
        if item.get("hidden"): issue("L-DESIGNATOR", "designator is hidden")
        if item.get("autoposition", True) or "at_internal" not in item:
            issue("L-DESIGNATOR", "designator is auto-positioned; it needs the fixed house anchor")
        if "color" in item and _rgb(item["color"]) != style.DESIGNATOR_COLOR:
            issue("L-DESIGNATOR", f"designator colour {_rgb(item['color'])}, expected {style.DESIGNATOR_COLOR}")
        font = item.get("font_spec")
        if font and (font.get("name"), font.get("size_internal")) != style.FONT:
            issue("L-DESIGNATOR", f"designator font {font.get('name')} {font.get('size_internal')}, expected Times New Roman 10")
        if int(item.get("orientation", 0)) != 0: issue("L-DESIGNATOR", "designator is not horizontal")
    parameters = [p for p in primitives if p.get("kind") == "parameter"]
    comment = [p for p in parameters if str(p.get("name", "")).lower() == "comment"]
    if not comment: issue("L-PARAMETER", "no Comment parameter")
    for item in comment:
        if item.get("hidden"): issue("L-PARAMETER", "Comment is hidden")
        if item.get("autoposition", True) or "at_internal" not in item:
            issue("L-PARAMETER", "Comment is auto-positioned; it needs the fixed house anchor")
    for item in parameters:
        if str(item.get("name", "")).lower() != "comment" and not item.get("hidden"):
            issue("L-PARAMETER", f"parameter {item.get('name')} is visible; only designator and comment show")

    parts = sorted({int(p.get("part", 1)) for p in primitives if p.get("kind") == "pin"}) or [1]
    for part in parts:
        _lint_part(name, prefix, part, [p for p in primitives if int(p.get("part", 1)) in (part, 0) and p.get("kind") not in ("designator", "parameter")],
                   [p for p in primitives if p.get("kind") == "pin"], issue)
    return issues


def _lint_part(name: str, prefix: str, part: int, prims: list[dict], all_pins: list[dict], issue) -> None:
    pins = [p for p in prims if p.get("kind") == "pin"]
    rects = [p for p in prims if p.get("kind") == "rectangle"]
    bodies = [r for r in rects if _rgb(r.get("area_color")) == style.BODY_FILL]
    boxed = bool(bodies)
    graphics = [p for p in prims if p.get("kind") in ("line", "polyline", "polygon", "rectangle", "arc", "ellipse")]
    where = f"part {part}"
    for pin in pins:
        if _rgb(pin.get("color", 0)) != style.PIN_COLOR: issue("L-COLOUR", f"pin {pin.get('designator')} is not black")
        name_ = str(pin.get("name", ""))
        if _plain(name_) != _plain(name_).upper(): issue("L-NAME", f"pin {pin.get('designator')} name {name_!r} is not uppercase")
        stem = re.sub(r"(_N|#)$", "", name_)
        if stem != name_ and not any(str(o.get("name")) == stem + "_P" for o in all_pins):
            issue("L-NAME", f"pin {pin.get('designator')} {name_}: active-low needs the overbar, not a suffix")
        at = _pt(pin["at_internal"]); length = _mil(int(pin["length_internal"])); orient = int(pin.get("orientation", 0))
        dx, dy = DIRECTION[orient]
        hot = (at[0] + dx * length, at[1] + dy * length)
        if hot[0] % style.GRID or hot[1] % style.GRID:
            issue("L-GRID", f"pin {pin.get('designator')} hot spot {hot} is off the 100 mil grid")
    for item in graphics:
        if item in bodies: continue
        if _rgb(item.get("color")) != style.GLYPH:
            issue("L-COLOUR", f"{item.get('kind')} in {where} is {_rgb(item.get('color'))}, glyph strokes are {style.GLYPH}")
        if not boxed and int(item.get("line_width", 0)) != 1:
            issue("L-STROKE", f"glyph {item.get('kind')} in {where} must use the Small stroke")
    if boxed:
        _lint_boxed(prefix, where, pins, bodies, all_pins, issue)
    else:
        _lint_glyph(where, pins, graphics, issue)


def _lint_glyph(where: str, pins: list[dict], graphics: list[dict], issue) -> None:
    segments = [seg for item in graphics for seg in _segments(item)]
    for pin in pins:
        des = pin.get("designator")
        if int(pin["length_internal"]) != 100 * MIL: issue("L-LENGTH", f"glyph pin {des} must be 100 mil")
        if pin.get("show_name", True) or pin.get("show_designator", True):
            issue("L-TEXT", f"glyph pin {des} shows its name or number")
        at = _pt(pin["at_internal"])
        if not segments or min(_distance(at, seg) for seg in segments) > 0.5:
            issue("L-ANCHOR", f"glyph pin {des} does not meet the glyph ({at})")
    if len(pins) == 2:
        if any(int(p.get("orientation", 0)) not in (0, 2) for p in pins):
            issue("L-SIDE", f"two-terminal glyph in {where} must be horizontal")
        else:
            first = min(pins, key=lambda p: str(p.get("designator")))
            if int(first.get("orientation", 0)) != 2: issue("L-SIDE", "pin 1 / A / + belongs on the left")


def _lint_boxed(prefix: str, where: str, pins: list[dict], bodies: list[dict], all_pins: list[dict], issue) -> None:
    for body in bodies:
        if _rgb(body.get("color")) != style.BODY_LINE or int(body.get("line_width", 0)) != 0 or not body.get("solid"):
            issue("L-COLOUR", f"body in {where} needs {style.BODY_LINE} Smallest outline and a solid {style.BODY_FILL} fill")
    (x1, y1), (x2, y2) = _pt(bodies[0]["at_internal"]), _pt(bodies[0]["corner_internal"])
    left, right, bottom, top = min(x1, x2), max(x1, x2), min(y1, y2), max(y1, y2)
    if any(v % style.GRID for v in (left, right, bottom, top)): issue("L-BODY", f"body in {where} is off the 100 mil grid")
    want = style.dense_pin_length(prefix, [str(p.get("designator")) for p in all_pins])
    columns: dict[str, list[dict]] = {"left": [], "right": []}
    for pin in pins:
        des = pin.get("designator"); orient = int(pin.get("orientation", 0)); at = _pt(pin["at_internal"])
        if int(pin["length_internal"]) != want * MIL: issue("L-LENGTH", f"pin {des} must be {want} mil")
        if not (pin.get("show_name", True) and pin.get("show_designator", True)):
            issue("L-TEXT", f"boxed pin {des} must show its name and number")
        if orient not in (0, 2):
            issue("L-SIDE", f"pin {des} is on the top or bottom edge; boxed symbols use left and right only"); continue
        side = "left" if orient == 2 else "right"
        if at[0] != (left if side == "left" else right):
            issue("L-ANCHOR", f"pin {des} does not start on the {side} body edge (or points into the body)")
        if not bottom < at[1] < top:
            issue("L-ANCHOR", f"pin {des} sits on a body corner or outside the body")
        columns[side].append(pin)
    for col in columns.values(): col.sort(key=lambda p: -p["at_internal"][1])
    occupied = sorted({p["at_internal"][1] for p in pins}, reverse=True)
    if occupied and (_mil(occupied[0]) != top - style.GRID or _mil(occupied[-1]) != bottom + style.GRID):
        issue("L-BODY", f"body in {where} is not the smallest fit (one empty row above the first and below the last pin)")
    names = {side: [str(p.get("name", "")) for p in col] for side, col in columns.items()}
    need = style.body_width(names["left"], names["right"])
    if right - left < need: issue("L-BODY", f"body in {where} is {right - left:g} mil wide; the pin names need {need}")
    elif right - left > need: issue("L-BODY", f"body in {where} is {right - left:g} mil wide; the smallest fit is {need}")
    if right - left > style.MAX_WIDTH: issue("L-BODY", f"body in {where} exceeds {style.MAX_WIDTH} mil")
    roles = {id(p): _role(p) for p in pins}
    connector = prefix in style.CONNECTOR_PREFIXES
    power_unit = pins and all(roles[id(p)] in ("supply", "ground") for p in pins)
    if connector and columns["left"] and columns["right"]:
        issue("L-PLACE", "connector pins belong on one edge (the edge facing the circuit)")
    for pin in pins:
        role, side = roles[id(pin)], ("left" if int(pin.get("orientation", 0)) == 2 else "right")
        if connector: continue
        if power_unit:
            if role == "supply" and side != "left": issue("L-PLACE", f"power unit: supply {pin.get('name')} goes left")
            if role == "ground" and side != "right" and any(roles[id(p)] == "supply" for p in pins):
                issue("L-PLACE", f"power unit: ground {pin.get('name')} goes right")
        elif role in ("supply", "ground") and side != "left":
            issue("L-PLACE", f"{role} {pin.get('name')} belongs on the left edge")
    if not power_unit:
        for col in columns.values():
            seq = [roles[id(p)] for p in col]
            if "supply" in seq and seq[0] != "supply": issue("L-PLACE", "supplies belong at the top of their edge")
            grounds = [i for i, r in enumerate(seq) if r == "ground"]
            if grounds and grounds[-1] != len(seq) - 1: issue("L-PLACE", "grounds belong at the bottom of their edge")
            if grounds and _mil(col[-1]["at_internal"][1]) != bottom + style.GRID and not connector:
                issue("L-PLACE", "grounds sit on the bottom row of the body")
            last = [i for i, p in enumerate(col) if LAST.match(_plain(str(p.get("name", ""))).upper())]
            if last and last[-1] != len(col) - 1: issue("L-PLACE", "DAP / shield comes last, below the grounds")
    for col in columns.values():
        for a, b in zip(col, col[1:]):
            if a["at_internal"][1] - b["at_internal"][1] != style.GRID * MIL: continue
            ra, rb = roles[id(a)], roles[id(b)]
            na, nb = _plain(str(a.get("name", ""))), _plain(str(b.get("name", "")))
            if (ra != rb) or (ra in ("supply", "ground") and na != nb):
                issue("L-GROUP", f"{na} and {nb} are different groups or rails on adjacent rows; leave one empty row")
            col_names = {_plain(str(o.get("name"))) for o in col}
            pair_a = na[-1:] in ("P", "N") and na[:-1] + ("N" if na.endswith("P") else "P") in col_names
            pair_b = nb[-1:] in ("P", "N") and nb[:-1] + ("N" if nb.endswith("P") else "P") in col_names
            if (pair_a or pair_b) and not (pair_a and pair_b and na[:-1] == nb[:-1]):
                issue("L-GROUP", f"differential pair next to {na if pair_b else nb}; leave one empty row")


def lint_bundle(bundle: dict) -> dict:
    """Lint every symbol of a library bundle (short or full form)."""
    from .library_form import expand
    full = expand(bundle)
    findings: list[dict] = []
    names = []
    for resource in full.get("resources", []):
        if resource.get("kind") != "symbol": continue
        names.append(resource["name"])
        findings.extend(lint_symbol(resource["name"], resource.get("spec", {}).get("primitives", [])))
    errors = [f for f in findings if f["severity"] == "error"]
    return {"status": "clean" if not errors else "violations", "symbols": len(names),
            "errors": len(errors), "warnings": len(findings) - len(errors), "findings": findings}


def lint_managed_operations(operations: Iterable[dict]) -> dict:
    """Lint managed SchLib create/update operations (``managed_symbol``) before they are sent."""
    findings: list[dict] = []
    count = 0
    for op in operations:
        if op.get("action") == "delete": continue
        count += 1
        findings.extend(lint_symbol(op["name"], op.get("primitives", [])))
    errors = [f for f in findings if f["severity"] == "error"]
    return {"status": "clean" if not errors else "violations", "symbols": count,
            "errors": len(errors), "warnings": len(findings) - len(errors), "findings": findings}


def format_findings(report: dict) -> list[str]:
    lines = [f"{f['symbol']}: {f['rule']} {f['message']}" for f in report["findings"]]
    lines.append(f"{report['symbols']} symbol(s), {report['errors']} error(s), {report['warnings']} warning(s)")
    return lines
