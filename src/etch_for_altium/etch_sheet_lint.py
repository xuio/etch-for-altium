"""Layout contract for a drawn schematic sheet: does it read like a human drawing in Altium's default style?

Input is what Altium itself reports for a saved SchDoc: the primitives from ``schematic.inspect``
(``include_primitives``) and, for text extents, the SVG Altium's painter exports for ``etch render``.
Every rule is a plain check that names the objects involved, so a drawing (by etch or by hand) is judged
the same way every time. Coordinates are Altium internal units (1 mil = 10 000).
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from decimal import Decimal, InvalidOperation

from . import drawing_profile, sch_layout_lint
from .drawing_profile import DrawingProfile

MIL = 10_000
GRID = 100 * MIL
GROUND_STYLES = {"power_gnd", "signal_gnd", "earth"}
# Altium label orientation in degrees: rails point up (90), grounds point down (270).
RAIL_UP, GROUND_DOWN = 90, 270
_SVG_ROOT = re.compile(r"<svg\b[^>]*>", re.IGNORECASE)
_VIEWBOX = re.compile(r"""viewBox\s*=\s*["']\s*([-\d.eE+]+)[\s,]+([-\d.eE+]+)[\s,]+([-\d.eE+]+)[\s,]+([-\d.eE+]+)""")
_TEXT = re.compile(r"""<text\s+x\s*=\s*"([-\d.]+)"\s+y\s*=\s*"([-\d.]+)"\s+font-size\s*=\s*"([\d.]+)px"[^>]*>([^<]*)</text>""")
_ROTATE = re.compile(r"""transform\s*=\s*"\s*rotate\(\s*([-\d.]+)""")


@dataclass
class Finding:
    rule: str
    severity: str  # "error" or "warning"
    message: str
    objects: list[str] = field(default_factory=list)

    def as_dict(self) -> dict:
        return {"rule": self.rule, "severity": self.severity, "message": self.message, "objects": self.objects}


def _kind(item: dict) -> str:
    return (item.get("specific") or {}).get("kind") or item.get("kind") or ""


def _xy(point: dict | None) -> tuple[int, int] | None:
    if not isinstance(point, dict) or "x" not in point:
        return None
    return int(point["x"]), int(point["y"])


def _name(item: dict) -> str:
    return str(item.get("unique_id") or item.get("identifier") or "?")


def _wire_ends(primitives: list[dict]) -> tuple[set[tuple[int, int]], list[list[tuple[int, int]]]]:
    ends, polylines = set(), []
    for item in primitives:
        if _kind(item) not in {"wire", "bus"}:
            continue
        vertices = [_xy(vertex) for vertex in (item.get("specific") or {}).get("vertices", [])]
        vertices = [vertex for vertex in vertices if vertex is not None]
        if len(vertices) >= 2:
            ends.update((vertices[0], vertices[-1]))
            polylines.append(vertices)
    return ends, polylines


def _on_wire(point: tuple[int, int], polylines: list[list[tuple[int, int]]]) -> bool:
    x, y = point
    for vertices in polylines:
        for (x1, y1), (x2, y2) in zip(vertices, vertices[1:]):
            if x1 == x2 == x and min(y1, y2) <= y <= max(y1, y2):
                return True
            if y1 == y2 == y and min(x1, x2) <= x <= max(x1, x2):
                return True
    return False


def svg_text_boxes(svg_text: str) -> list[tuple[str, str, tuple[float, float, float, float]]]:
    """(object id, text, box in Altium internal units) for every text Altium painted, from its own SVG."""
    root = _SVG_ROOT.search(svg_text)
    box = _VIEWBOX.search(root.group(0)) if root else None
    if box is None:
        return []
    # Altium's SVG uses 6.4 units per mil on schematics (viewBox width / sheet width).
    scale = MIL / 6.4
    boxes, depth_owner = [], []
    tokens = re.finditer(r"<g\b([^>]*)>|</g>|<text\b[^>]*>[^<]*</text>", svg_text)
    for token in tokens:
        piece = token.group(0)
        if piece.startswith("<g"):
            named = re.search(r'id\s*=\s*"([^"]+)"', token.group(1) or "")
            depth_owner.append(named.group(1) if named else "")
            continue
        if piece == "</g>":
            if depth_owner:
                depth_owner.pop()
            continue
        match = _TEXT.match(piece)
        if not match:
            continue
        x, y, size = float(match.group(1)), float(match.group(2)), float(match.group(3))
        text = match.group(4)
        if not text.strip():
            continue
        width, height = 0.5 * size * len(text), 0.72 * size
        rotated = _ROTATE.search(piece)
        rotation = float(rotated.group(1)) if rotated else 0.0
        if abs(rotation) % 180 == 90:  # rotated -90: text runs upward from (x, y)
            x0, x1, y0, y1 = x - height, x, y - width, y
        else:
            x0, x1, y0, y1 = x, x + width, y - height, y
        # The owner is the top-level sheet object (the group right under DocumentItemsGroup), so a part's
        # pin numbers, designator and comment count as one object.
        owner = ""
        if "DocumentItemsGroup" in depth_owner:
            nested = depth_owner[depth_owner.index("DocumentItemsGroup") + 1:]
            owner = nested[0] if nested else ""
        # SVG y grows downward and is negated; convert to Altium internal units (y up).
        boxes.append((owner, text, (x0 * scale, -y1 * scale, x1 * scale, -y0 * scale)))
    return boxes


def svg_part_bodies(svg_text: str, parts: set[str]) -> list[tuple[str, tuple[float, float, float, float]]]:
    """Filled rectangles Altium painted inside each part's group (its body), in Altium internal units."""
    scale = MIL / 6.4
    result, stack = [], []
    for token in re.finditer(r"<g\b([^>]*)>|</g>|<rect\b[^>]*/>", svg_text):
        piece = token.group(0)
        if piece.startswith("<g"):
            named = re.search(r'id\s*=\s*"([^"]+)"', token.group(1) or "")
            stack.append(named.group(1) if named else "")
            continue
        if piece == "</g>":
            if stack:
                stack.pop()
            continue
        owner = next((name for name in stack if name in parts), None)
        values = {key: float(value) for key, value in re.findall(r'\b(x|y|width|height)\s*=\s*"([-\d.]+)"', piece)}
        if owner and "fill=" in piece and {"x", "y", "width", "height"} <= set(values):
            x, y, w, h = values["x"], values["y"], values["width"], values["height"]
            result.append((owner, (x * scale, -(y + h) * scale, (x + w) * scale, -y * scale)))
    return result


def _overlap(a: tuple[float, float, float, float], b: tuple[float, float, float, float], margin: float = 0.0) -> bool:
    return a[0] < b[2] - margin and b[0] < a[2] - margin and a[1] < b[3] - margin and b[1] < a[3] - margin


def _segment_hits(a: tuple[int, int], b: tuple[int, int], box: tuple[float, float, float, float], margin: float) -> bool:
    """Axis-parallel wire segment a-b passes through the box shrunk by ``margin``."""
    x0, y0, x1, y1 = box[0] + margin, box[1] + margin, box[2] - margin, box[3] - margin
    if x0 >= x1 or y0 >= y1:
        return False
    if a[0] == b[0]:
        return x0 < a[0] < x1 and min(a[1], b[1]) < y1 and max(a[1], b[1]) > y0
    if a[1] == b[1]:
        return y0 < a[1] < y1 and min(a[0], b[0]) < x1 and max(a[0], b[0]) > x0
    return False


def _body(item: dict) -> tuple[float, float, float, float] | None:
    bounds = (item.get("specific") or {}).get("body_bounds")
    if isinstance(bounds, dict) and {"x1", "y1", "x2", "y2"} <= set(bounds):
        return (min(bounds["x1"], bounds["x2"]), min(bounds["y1"], bounds["y2"]), max(bounds["x1"], bounds["x2"]), max(bounds["y1"], bounds["y2"]))
    return None


def _percent(value: str) -> Decimal | None:
    text = str(value or "").strip().replace("\u00b1", "").replace("+/-", "").rstrip("%").strip()
    try:
        return Decimal(text)
    except InvalidOperation:
        return None


def passive_visible_parameters(prefix: str, parameters: dict[str, str], profile: DrawingProfile | None = None) -> set[str]:
    """Parameters a placed passive must show (sheet.passive_value_text): the value line, a resistor's tolerance
    unless it is exactly 1 %, a capacitor's voltage rating, and tolerance + dielectric for a non-standard class."""
    rule = (profile or drawing_profile.active()).get("sheet.passive_value_text")
    shown = {rule["value_parameter"]}
    if prefix == "R" and "Tolerance" in parameters:
        if rule["resistor_tolerance_visibility"] != "visible_unless_normalized_exactly_1_percent" or _percent(parameters["Tolerance"]) != 1:
            shown.add("Tolerance")
    if prefix == "C":
        if rule["capacitor_voltage_rating_visible"]: shown.add("Voltage Rating")
        special = rule["capacitor_special_quality"]
        if str(parameters.get(special["parameter"], special["standard_value"])).upper() != special["standard_value"]:
            shown.update(special["visible"])
    return shown


def lint(primitives: list[dict], svg_text: str | None = None, *, title_fields: tuple[str, ...] | None = None,
         profile: DrawingProfile | None = None, symbols: dict[str, dict] | None = None, sheet_name: str = "") -> dict:
    """Sheet layout contract; ``advisory`` adds the SCH-LINT2B layout rows (never counted, never blocking)."""
    p = profile or drawing_profile.active()
    sheet = p.get("sheet")
    grid = int(sheet["grid_mil"]) * MIL
    title_fields = tuple(title_fields or sheet["title_block_fields"])
    ground_styles = set(sheet["power_port_direction"]["ground_styles"])
    ground_down, rail_up = int(sheet["power_port_direction"]["ground_deg"]), int(sheet["power_port_direction"]["rail_deg"])
    min_wire = {"smallest": 0, "small": 1, "medium": 2, "large": 3}[sheet["wire_minimum_line_width"]]
    text_margin, wire_margin = int(sheet["text_overlap_margin_mil"]) * MIL, int(sheet["text_wire_margin_mil"]) * MIL
    body_margin = int(sheet["text_in_body_margin_mil"]) * MIL
    findings: list[Finding] = []
    ends, polylines = _wire_ends(primitives)

    for item in primitives:
        kind, spec = _kind(item), item.get("specific") or {}
        at = _xy(item.get("location"))
        if kind in {"wire", "bus"} and int(spec.get("line_width", 0)) < min_wire:
            findings.append(Finding("wire-width", "error", "wire drawn at Smallest; Altium's default is Small", [_name(item)]))
        if kind in {"wire", "bus", "net-label", "power-port", "port", "junction", "component", "no_erc"} and at is not None:
            points = [at] + [p for p in (_xy(v) for v in spec.get("vertices", [])) if p is not None]
            if any(x % grid or y % grid for x, y in points):
                findings.append(Finding("grid", "error", "not on the 100 mil grid", [_name(item)]))
        if kind == "net-label" and at is not None:
            if int(spec.get("orientation", 0)) % 180:
                findings.append(Finding("label-horizontal", "error", "net label is vertical; write labels horizontally", [_name(item)]))
            if at not in ends:
                findings.append(Finding("label-at-wire-end", "warning", "net label is not at a wire end", [_name(item)]))
            if not _on_wire(at, polylines):
                findings.append(Finding("label-on-wire", "error", "net label does not sit on a wire", [_name(item)]))
        if kind == "power-port" and at is not None:
            style, orientation = spec.get("style_name"), spec.get("orientation")
            if style is not None and orientation is not None:
                wanted = ground_down if style in ground_styles else rail_up
                if int(orientation) != wanted:
                    direction = "down" if wanted == ground_down else "up"
                    findings.append(Finding("power-direction", "error", f"{style} port {spec.get('name')} must point {direction}", [_name(item)]))
            if style is None:
                findings.append(Finding("power-style-unread", "warning", "power-port style not reported by the host", [_name(item)]))
            if at not in ends:
                findings.append(Finding("power-at-wire-end", "warning", "power port is not at a wire end", [_name(item)]))
        params = spec.get("parameters")
        if kind == "component" and isinstance(params, list):
            designator = str(spec.get("designator") or "")
            prefix = designator.rstrip("0123456789?")
            values = {str(x.get("name")): str(x.get("value", "")) for x in params if isinstance(x, dict)}
            if prefix in ("R", "C"):
                for wanted_name in sorted(passive_visible_parameters(prefix, values, p)):
                    entry = next((x for x in params if isinstance(x, dict) and x.get("name") == wanted_name), None)
                    if entry is not None and entry.get("hidden"):
                        findings.append(Finding("value-text", "error", f"{designator}: {wanted_name} must be visible", [_name(item)]))

    if svg_text:
        boxes = svg_text_boxes(svg_text)
        # Text of one object must not overlap text of another object (designators, comments, labels, ports).
        for index, (owner, text, box) in enumerate(boxes):
            for other_owner, other_text, other_box in boxes[index + 1:]:
                if owner and other_owner and owner != other_owner and _overlap(box, other_box, text_margin):
                    findings.append(Finding("text-overlap", "error", f"'{text}' overlaps '{other_text}'", [owner, other_owner]))
        # Text must not be crossed by a wire it does not belong to (net labels sit on their own wire).
        labels = {_name(item) for item in primitives if _kind(item) in {"net-label", "power-port", "port"}}
        for owner, text, box in boxes:
            if not owner or owner in labels:
                continue
            for vertices in polylines:
                if any(_segment_hits(a, b, box, wire_margin) for a, b in zip(vertices, vertices[1:])):
                    findings.append(Finding("text-on-wire", "error", f"'{text}' is crossed by a wire", [owner]))
                    break
        # Text of one object must not sit inside another part's body.
        parts = {_name(item) for item in primitives if _kind(item) == "component"}
        bodies = [(_name(item), _body(item)) for item in primitives if _kind(item) == "component" and _body(item)]
        bodies += svg_part_bodies(svg_text, parts)
        for owner, text, box in boxes:
            for part, body in bodies:
                if owner and body and owner != part and _overlap(box, body, body_margin):
                    findings.append(Finding("text-in-body", "error", f"'{text}' overlaps the body of {part}", [owner, part]))
        values = [text for owner, text, _ in boxes if owner.startswith("ETBL")]
        if len(values) < len(title_fields):
            findings.append(Finding("title-block", "error", f"title block shows {len(values)} of {len(title_fields)} fields", []))

    errors = sum(1 for finding in findings if finding.severity == "error")
    return {"status": "clean" if errors == 0 else "violations", "errors": errors,
            "warnings": len(findings) - errors, "findings": [finding.as_dict() for finding in findings],
            "advisory": sch_layout_lint.advisory(primitives, symbols, sheet=sheet_name, profile=p),
            "profile": p.identity()}


def format_findings(report: dict) -> list[str]:
    lines = [f"{finding['severity']}: {finding['rule']} {finding['message']} ({', '.join(finding['objects'])})"
             for finding in report["findings"]]
    lines += [f"advisory: {row['kind']} {row['message']} at ({row['location']['x_mil']:g}, {row['location']['y_mil']:g}) mil; "
              f"fix: {row['fix']}" for row in report.get("advisory") or []]
    checks = "" if report.get("text_checks", True) else " (no --svg: text checks skipped)"
    profile = report.get("profile") or {}
    rules_used = f" [drawing profile {profile['name']} {profile['hash'][:12]}]" if profile else ""
    advisory = f", {len(report['advisory'])} advisory row(s)" if report.get("advisory") else ""
    lines.append(f"{report['errors']} error(s), {report['warnings']} warning(s){advisory}{checks}{rules_used}")
    return lines
