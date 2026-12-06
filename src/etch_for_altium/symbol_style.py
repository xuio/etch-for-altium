"""Schematic symbols drawn by construction (docs/SYMBOL-STYLE.md).

Callers describe *what* a symbol has (pins with roles, grouped by function); this module decides *where*
everything goes: pin side, order, spacing and length, the body size, colours, stroke widths and the
designator/comment anchors. The result is a neutral symbol model that the emitters turn into a library
bundle resource (``to_bundle_resource``) or a Symbol IR document's geometry (``to_symbol_ir_geometry``).
A spec that cannot satisfy a rule raises :class:`SymbolStyleError`; nothing is silently bent.
"""

from __future__ import annotations

from dataclasses import dataclass, field
import math
import re
from typing import Any

GRID = 100
BODY_LINE = "#800000"
BODY_FILL = "#FFFFB0"
GLYPH = "#0000FF"
PIN_COLOR = "#000000"
DESIGNATOR_COLOR = "#000080"
FONT = ("Times New Roman", 10)
GLYPH_STROKE = "small"
BODY_STROKE = "smallest"
CHAR_MIL, NAME_MARGIN, CENTER_GAP, ONE_SIDE_GAP, MIN_WIDTH = 65, 70, 150, 100, 400
MAX_WIDTH, MAX_HEIGHT = 3000, 5400
ROLES = ("supply", "ground", "input", "output", "bidirectional", "passive", "unused")
ELECTRICAL = {"supply": "power", "ground": "power", "input": "input", "output": "output",
              "bidirectional": "bidirectional", "passive": "passive", "unused": "passive"}
CONNECTOR_PREFIXES = ("J", "P", "CN")
LAST_GROUND = re.compile(r"^(DAP|SHIELD|SH|CHASSIS)\b")
JUSTIFY = {"bottom-left": "Bottom Left", "bottom-center": "Bottom Center",
           "top-left": "Top Left", "top-center": "Top Center"}


class SymbolStyleError(ValueError):
    """A symbol spec that the style rules cannot draw."""


@dataclass
class Pin:
    designator: str
    name: str
    role: str
    electrical: str | None = None
    original_name: str | None = None
    pair: str | None = None
    polarity: str | None = None
    active_low: bool = False
    extra: dict = field(default_factory=dict)


@dataclass
class Group:
    name: str
    pins: list[Pin]
    side: str | None = None


@dataclass
class Part:
    name: str
    groups: list[Group]
    kind: str = "signal"  # "signal" or "power" (power-only unit)
    atomic_height_exception: str | None = None
    # Sequential parts give every group its own rows across both edges (top-to-bottom block order, e.g. DDR
    # clock/special/address/data). Parts with a differential pair and power units are always sequential, so a
    # pair or a rail never shares a row with another group on the opposite edge.
    sequential: bool = False


def text_width(name: str) -> int:
    """Estimated rendered width (mil) of a pin name; overbar markers take no room."""
    return len(name.replace("\\", "")) * CHAR_MIL


def body_width(left: list[str], right: list[str]) -> int:
    """Smallest 100 mil body width that fits the left and right pin names (docs/SYMBOL-STYLE.md)."""
    wl = max((text_width(n) for n in left), default=0)
    wr = max((text_width(n) for n in right), default=0)
    if left and right: need = 2 * NAME_MARGIN + wl + wr + CENTER_GAP
    else: need = NAME_MARGIN + max(wl, wr) + ONE_SIDE_GAP
    return max(MIN_WIDTH, math.ceil(need / GRID) * GRID)


def overbar(name: str) -> str:
    return "".join(ch + "\\" for ch in name)


def dense_pin_length(prefix: str, designators: list[str]) -> int:
    """300 mil only for a dense ``U`` part (numeric > 199 or ball names of 3+ characters), else 200."""
    dense = [d for d in designators if d != "DAP" and ((d.isdigit() and int(d) > 199) or (not d.isdigit() and len(d) >= 3))]
    return 300 if prefix == "U" and len(dense) >= 3 and len(dense) * 5 >= len(designators) else 200


def _check_pin(pin: Pin) -> None:
    if pin.role not in ROLES:
        raise SymbolStyleError(f"pin {pin.designator}: role {pin.role!r} is not one of {', '.join(ROLES)}")
    if not pin.name or not pin.designator:
        raise SymbolStyleError("every pin needs a name and a designator")
    if re.search(r"(_N|#)$", pin.name) and not pin.pair:
        raise SymbolStyleError(f"pin {pin.designator} {pin.name}: mark it active_low instead of a _N/# suffix")


def _group_side(group: Group, part: Part, kind: str, edge: str | None) -> str:
    roles = {pin.role for pin in group.pins}
    if "supply" in roles and "ground" in roles:
        raise SymbolStyleError(f"group {group.name}: supplies and grounds are distinct rails; use two groups")
    if kind == "connector":
        if group.side and group.side != edge:
            raise SymbolStyleError(f"connector group {group.name}: every pin sits on the declared edge {edge}")
        return edge  # type: ignore[return-value]
    if part.kind == "power":
        if roles - {"supply", "ground"}:
            raise SymbolStyleError(f"power unit {part.name}: only supply and ground pins belong here")
        expected = "left" if roles == {"supply"} else "right"
        if group.side and group.side != expected:
            raise SymbolStyleError(f"power unit {part.name}: supplies go left, grounds right")
        return expected
    if roles & {"supply", "ground"}:
        if group.side not in (None, "left"):
            raise SymbolStyleError(f"group {group.name}: supplies and grounds sit on the left edge")
        return "left"
    if group.side:
        if group.side not in ("left", "right"):
            raise SymbolStyleError(f"group {group.name}: side must be left or right (no top or bottom pins)")
        return group.side
    if roles == {"unused"}: return "right"
    outputs = sum(pin.role == "output" for pin in group.pins)
    return "right" if outputs * 2 > len(group.pins) else "left"


def _group_rows(group: Group) -> list[Pin | None]:
    """One group's rows: a differential pair keeps adjacent rows with an empty row around it."""
    rows: list[Pin | None] = []
    pins = list(group.pins)
    seen: set[str] = set()
    for pin in pins:
        if pin.pair:
            if pin.pair in seen: continue
            seen.add(pin.pair)
            members = sorted((p for p in pins if p.pair == pin.pair), key=lambda p: 0 if p.polarity == "p" else 1)
            if len(members) != 2 or {p.polarity for p in members} != {"p", "n"}:
                raise SymbolStyleError(f"pair {pin.pair}: exactly one p and one n pin required")
            if rows and rows[-1] is not None: rows.append(None)
            rows.extend(members); rows.append(None)
        else:
            rows.append(pin)
    while rows and rows[-1] is None: rows.pop()
    return rows


def _join(groups: list[Group]) -> list[Pin | None]:
    rows: list[Pin | None] = []
    for group in groups:
        if rows: rows.append(None)
        rows.extend(_group_rows(group))
    return rows


def _column(groups: list[Group]) -> tuple[list[Pin | None], list[Pin | None]]:
    """Top block (supplies, signals, unused) and bottom block (grounds; DAP/shield last)."""
    supplies = [g for g in groups if g.pins and all(p.role == "supply" for p in g.pins)]
    grounds = [g for g in groups if g.pins and all(p.role == "ground" for p in g.pins)]
    unused = [g for g in groups if g.pins and all(p.role == "unused" for p in g.pins)]
    signals = [g for g in groups if g.pins and g not in supplies and g not in grounds and g not in unused]
    grounds.sort(key=lambda g: 1 if any(LAST_GROUND.match(p.name.upper()) for p in g.pins) else 0)
    return _join(supplies + signals + unused), _join(grounds)


def boxed(name: str, prefix: str, parts: list[Part], *, description: str = "", kind: str = "chip",
          edge: str | None = None, pin_length: int | None = None) -> dict:
    """Lay out a boxed symbol (chip or connector) from grouped pins."""
    if kind not in ("chip", "connector"):
        raise SymbolStyleError("boxed kind must be chip or connector")
    if kind == "connector" and edge not in ("left", "right"):
        raise SymbolStyleError(f"{name}: a connector declares the edge facing the circuit (left or right)")
    if kind == "chip" and edge is not None:
        raise SymbolStyleError(f"{name}: only connectors declare an edge")
    if not parts:
        raise SymbolStyleError(f"{name}: at least one part required")
    every = [pin for part in parts for group in part.groups for pin in group.pins]
    for pin in every: _check_pin(pin)
    if len({pin.designator for pin in every}) != len(every):
        raise SymbolStyleError(f"{name}: pin designators must be unique")
    length = pin_length or dense_pin_length(prefix, [pin.designator for pin in every])
    if length not in (200, 300):
        raise SymbolStyleError(f"{name}: boxed pins are 200 mil (300 mil for dense U parts)")
    if length == 300 and dense_pin_length(prefix, [pin.designator for pin in every]) != 300:
        raise SymbolStyleError(f"{name}: 300 mil pins are only for dense U parts")
    out_parts = []
    for number, part in enumerate(parts, 1):
        sides: dict[str, list[Group]] = {"left": [], "right": []}
        for group in part.groups: sides[_group_side(group, part, kind, edge)].append(group)
        columns = {side: _column(groups) for side, groups in sides.items()}
        sequential = part.sequential or part.kind == "power" or any(p.pair for g in part.groups for p in g.pins)
        placed_rows: dict[str, list[tuple[int, Pin]]] = {"left": [], "right": []}
        if sequential:
            order = ([g for g in part.groups if all(p.role == "supply" for p in g.pins)] +
                     [g for g in part.groups if not all(p.role in ("supply", "ground") for p in g.pins)] +
                     sorted([g for g in part.groups if all(p.role == "ground" for p in g.pins)],
                            key=lambda g: 1 if any(LAST_GROUND.match(p.name.upper()) for p in g.pins) else 0))
            cursor = 0
            for group in order:
                side = next(side for side, groups in sides.items() if group in groups)
                rows = _group_rows(group)
                placed_rows[side] += [(cursor + i, p) for i, p in enumerate(rows) if p is not None]
                cursor += len(rows) + 1
            height_rows = cursor - 1
        else:
            height_rows = max(len(top) + (1 if top and bottom else 0) + len(bottom) for top, bottom in columns.values())
            for side, (top, bottom) in columns.items():
                placed_rows[side] = [(i, p) for i, p in enumerate(top) if p is not None] + \
                    [(height_rows - len(bottom) + i, p) for i, p in enumerate(bottom) if p is not None]
        if height_rows <= 0:
            raise SymbolStyleError(f"{name} part {part.name}: no pins")
        names = {side: [(p.name if not p.active_low else overbar(p.name.upper())) for p in top + bottom if p]
                 for side, (top, bottom) in columns.items()}
        width = body_width(names["left"], names["right"])
        height = (height_rows + 1) * GRID
        if width > MAX_WIDTH:
            raise SymbolStyleError(f"{name} part {part.name}: body would be {width} mil wide (cap {MAX_WIDTH}); "
                                   "split by interface or use a reviewed display alias")
        if height > MAX_HEIGHT and not part.atomic_height_exception:
            raise SymbolStyleError(f"{name} part {part.name}: body would be {height} mil high (fit {MAX_HEIGHT}); "
                                   "split by complete interface or name an atomic-height exception")
        pins = []
        for side, placed in placed_rows.items():
            for row, pin in placed:
                pins.append(_placed(pin, number, side, 0 if side == "left" else width, -(row + 1) * GRID, length,
                                    group=next(g.name for g in part.groups if pin in g.pins), labels=True))
        body = [0, -height, width, 0]
        out_parts.append({"part_id": number, "name": part.name, "kind": part.kind, "body": body,
                          "atomic_height_exception": part.atomic_height_exception, "pins": pins,
                          "graphics": [{"type": "rectangle", "bounds": body, "line_color": BODY_LINE,
                                        "fill_color": BODY_FILL, "line_width": BODY_STROKE, "solid": True}]})
    first = out_parts[0]["body"]
    return {"name": name, "prefix": prefix, "description": description, "style": "boxed", "kind": kind,
            "parts": out_parts,
            "designator": {"at": [first[0], first[3] + 50], "justification": "bottom-left"},
            "comment": {"at": [first[0], first[1] - 50], "justification": "top-left"}}


def _placed(pin: Pin, part: int, side: str, x: int, y: int, length: int, *, group: str, labels: bool,
            orientation: int | None = None) -> dict:
    shown = overbar(pin.name.upper()) if pin.active_low else pin.name.upper()
    return {"designator": str(pin.designator), "name": shown, "original_name": pin.original_name or pin.name,
            "role": pin.role, "electrical": pin.electrical or ELECTRICAL[pin.role], "part_id": part,
            "side": side, "at": [x, y], "length": length,
            "orientation": orientation if orientation is not None else (180 if side == "left" else 0),
            "show_name": labels, "show_number": labels, "group": group,
            "pair": pin.pair, "polarity": pin.polarity, "extra": dict(pin.extra)}


def _line(points: list[tuple[int, int]]) -> dict:
    return {"type": "line", "points": [list(p) for p in points], "color": GLYPH, "line_width": GLYPH_STROKE}


_LEADS = [_line([(-100, 0), (-30, 0)]), _line([(30, 0), (100, 0)])]
_PLATES = [_line([(-30, -100), (-30, 100)]), _line([(30, -100), (30, 100)])]
_DIODE = [_line([(-50, -50), (-50, 50), (50, 0), (-50, -50)]), _line([(50, -50), (50, 50)]),
          _line([(-100, 0), (-50, 0)]), _line([(50, 0), (100, 0)])]
_ARROWS = [_line([(0, 60), (50, 110)]), _line([(30, 110), (50, 110), (50, 90)]),
           _line([(40, 40), (90, 90)]), _line([(70, 90), (90, 90), (90, 70)])]
GLYPHS: dict[str, dict[str, Any]] = {
    "resistor": {"graphics": [_line([(-100, -40), (100, -40), (100, 40), (-100, 40), (-100, -40)])],
                 "pins": ("1", "2"), "extent": (-100, -40, 100, 40)},
    "capacitor": {"graphics": _LEADS + _PLATES, "pins": ("1", "2"), "extent": (-100, -100, 100, 100)},
    "capacitor-polarized": {"graphics": _LEADS + _PLATES + [_line([(-90, 70), (-50, 70)]), _line([(-70, 50), (-70, 90)])],
                            "pins": ("+", "-"), "extent": (-100, -100, 100, 100)},
    "diode": {"graphics": _DIODE, "pins": ("A", "K"), "extent": (-100, -50, 100, 50)},
    "led": {"graphics": _DIODE + _ARROWS, "pins": ("A", "K"), "extent": (-100, -50, 100, 110)},
    "testpoint": {"graphics": [_line([(0, 0), (50, 50), (0, 100), (-50, 50), (0, 0)])], "pins": ("1",),
                  "extent": (-50, 0, 50, 100)},
}


def glyph(glyph_class: str, name: str, prefix: str, *, description: str = "",
          designators: tuple[str, ...] | None = None) -> dict:
    """A direct-glyph symbol (no body box, 100 mil pins, hidden pin text) from the reviewed templates."""
    template = GLYPHS.get(glyph_class)
    if template is None:
        raise SymbolStyleError(f"unknown glyph {glyph_class!r}; known: {', '.join(sorted(GLYPHS))}")
    names = template["pins"]
    designators = designators or tuple(str(i + 1) for i in range(len(names)))
    if len(designators) != len(names):
        raise SymbolStyleError(f"{name}: glyph {glyph_class} has {len(names)} pin(s)")
    if len(names) == 1:
        pins = [_placed(Pin(designators[0], names[0], "passive"), 1, "bottom", 0, 0, 100, group="terminal",
                        labels=False, orientation=270)]
    else:
        pins = [_placed(Pin(designators[0], names[0], "passive"), 1, "left", -100, 0, 100, group="terminal", labels=False),
                _placed(Pin(designators[1], names[1], "passive"), 1, "right", 100, 0, 100, group="terminal", labels=False)]
    left, bottom, right, top = template["extent"]
    return {"name": name, "prefix": prefix, "description": description, "style": "glyph", "kind": glyph_class,
            "parts": [{"part_id": 1, "name": name, "kind": "signal", "body": [left, bottom, right, top],
                       "pins": pins, "graphics": [dict(item) for item in template["graphics"]]}],
            "designator": {"at": [0, max(top, 0) + 50 if len(names) > 1 else top + 50], "justification": "bottom-center"},
            "comment": {"at": [0, min(bottom, -100) - 50 if len(names) > 1 else -150], "justification": "top-center"}}


# ------------------------------------------------------------------ emitters

def _mil(value: int) -> str:
    return f"{value}mil"


def to_bundle_resource(symbol: dict) -> dict:
    """Library bundle (short form) resource for one single-part symbol."""
    if len(symbol["parts"]) != 1:
        raise SymbolStyleError(f"{symbol['name']}: the bundle emitter writes single-part symbols")
    part = symbol["parts"][0]
    prims: list[dict] = [_text("designator", symbol, symbol["designator"], value=symbol["prefix"] + "?"),
                         _text("parameter", symbol, symbol["comment"], value="*", name="Comment")]
    for item in part["graphics"]:
        if item["type"] == "rectangle":
            b = item["bounds"]
            prims.append({"kind": "rectangle", "at": [_mil(b[0]), _mil(b[1])], "corner": [_mil(b[2]), _mil(b[3])],
                          "color": item["line_color"], "area_color": item["fill_color"], "solid": True,
                          "line_width": item["line_width"]})
        elif len(item["points"]) == 2:
            a, c = item["points"]
            prims.append({"kind": "line", "at": [_mil(a[0]), _mil(a[1])], "corner": [_mil(c[0]), _mil(c[1])],
                          "color": item["color"], "line_width": item["line_width"]})
        else:
            prims.append({"kind": "polyline", "vertices": [[_mil(x), _mil(y)] for x, y in item["points"]],
                          "color": item["color"], "line_width": item["line_width"]})
    names = {"power": "Power", "input": "Input", "output": "Output", "bidirectional": "I/O", "io": "I/O",
             "passive": "Passive", "open-collector": "Open Collector", "high-impedance": "HiZ", "open-emitter": "Open Emitter"}
    for pin in part["pins"]:
        prims.append({"kind": "pin", "designator": pin["designator"], "name": pin["name"],
                      "at": [_mil(pin["at"][0]), _mil(pin["at"][1])], "length": _mil(pin["length"]),
                      "orientation": f"{pin['orientation']} Degrees", "electrical": names[pin["electrical"]],
                      "show_name": pin["show_name"], "show_designator": pin["show_number"], "color": PIN_COLOR})
    return {"address": "schlib.symbol." + symbol["name"].lower(), "kind": "symbol", "name": symbol["name"],
            "spec": {"description": symbol["description"], "implementations": [], "primitives": prims}}


def _text(kind: str, symbol: dict, anchor: dict, *, value: str, name: str | None = None) -> dict:
    item = {"kind": kind, "part": -1, "value": value, "at": [_mil(anchor["at"][0]), _mil(anchor["at"][1])],
            "autoposition": False, "justification": JUSTIFY[anchor["justification"]], "color": DESIGNATOR_COLOR}
    if name: item["name"] = name
    return item


def anchors_internal(symbol: dict) -> list[dict]:
    """Designator and Comment primitives (Altium internal units) for the managed SchLib writer."""
    from .native_units import mil_to_coord
    rgb = int(DESIGNATOR_COLOR[1:], 16)
    color = ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | (rgb >> 16)
    out = []
    for kind, anchor, value, name in (("designator", symbol["designator"], symbol["prefix"] + "?", "Designator"),
                                      ("parameter", symbol["comment"], "*", "Comment")):
        just = list(JUSTIFY).index(anchor["justification"])
        out.append({"kind": kind, "part": -1, "display_mode": 0, "name": name, "value": value,
                    "at_internal": [mil_to_coord(anchor["at"][0]), mil_to_coord(anchor["at"][1])],
                    "autoposition": False, "hidden": False, "show_name": False, "color": color,
                    "justification": {0: 0, 1: 1, 2: 6, 3: 7}[just]})
    return out


def to_symbol_ir_geometry(symbol: dict) -> dict:
    """Symbol IR ``parts``/``pins``/``graphics`` (mil) for the library-IR documents."""
    ir_parts, ir_pins, ir_graphics = [], [], []
    for part in symbol["parts"]:
        pid = part["part_id"]
        entry = {"id": re.sub(r"[^a-z0-9]+", "-", part["name"].lower()).strip("-"), "part_id": pid,
                 "name": part["name"], "kind": part["kind"], "body_bounds_mil": list(part["body"])}
        if part.get("atomic_height_exception"): entry["atomic_height_exception"] = part["atomic_height_exception"]
        ir_parts.append(entry)
        for pin in part["pins"]:
            extra = dict(pin["extra"])
            if pin["side"] not in ("left", "right"):
                raise SymbolStyleError(f"{symbol['name']}: Symbol IR pins are left or right")
            value = {"id": extra.pop("id", f"pin-{pin['designator']}".lower()), "designator": pin["designator"],
                     "name": pin["name"], "original_name": pin["original_name"], "part_id": pid,
                     "at_mil": list(pin["at"]), "side": pin["side"], "length_mil": pin["length"],
                     "electrical_type": pin["electrical"], "interface": extra.pop("interface", None),
                     "signal_role": extra.pop("signal_role", pin["role"]),
                     "power_domain": extra.pop("power_domain", None), "hidden": False}
            if pin["pair"]: value.update(pair_id=pin["pair"], polarity=pin["polarity"])
            value.update(extra)
            ir_pins.append(value)
        for index, item in enumerate(part["graphics"]):
            gid = f"{'body' if item['type'] == 'rectangle' else 'glyph'}-{pid}-{index}"
            if item["type"] == "rectangle":
                ir_graphics.append({"id": gid, "type": "rectangle", "part_id": pid, "bounds_mil": list(item["bounds"]),
                                    "line_color": item["line_color"], "fill_color": item["fill_color"],
                                    "line_width": item["line_width"], "solid": True})
            else:
                ir_graphics.append({"id": gid, "type": "line", "part_id": pid, "points_mil": [list(p) for p in item["points"]],
                                    "color": item["color"], "line_width": item["line_width"]})
    return {"parts": ir_parts, "pins": ir_pins, "graphics": ir_graphics,
            "symbol_kind": "passive-glyph" if symbol["style"] == "glyph" else symbol["kind"]}


def anchors_for_ir(document: dict) -> dict:
    """Recompute the fixed designator/comment anchors of a Symbol IR document (style-derived, not stored)."""
    first = sorted(document["parts"], key=lambda item: item["part_id"])[0]["body_bounds_mil"]
    if document.get("symbol_kind") == "passive-glyph":
        two = len([p for p in document["pins"] if p["part_id"] == 1]) > 1
        return {"name": document["name"], "prefix": document["designator_prefix"],
                "designator": {"at": [0, max(first[3], 0) + 50 if two else first[3] + 50], "justification": "bottom-center"},
                "comment": {"at": [0, min(first[1], -100) - 50 if two else -150], "justification": "top-center"}}
    return {"name": document["name"], "prefix": document["designator_prefix"],
            "designator": {"at": [first[0], first[3] + 50], "justification": "bottom-left"},
            "comment": {"at": [first[0], first[1] - 50], "justification": "top-left"}}
