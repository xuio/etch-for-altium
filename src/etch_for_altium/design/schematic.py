"""Schematic helper tools for the LLM in the loop (1.9.0, H167/H168: SCH-TOOLS2 = Q1 + G2 + G3).

Helpers, not a drawer: the caller chooses every symbol position and every wire path; these functions remove the
coordinate arithmetic and refuse drawings that break SHEET-DRAWING-PLAN-SPEC.md (lines 44-71: contact only at
on-grid endpoints/vertices, T joins only, no X joins, never through a terminal; line 72: a net label sits on a
wire vertex). Altium's compile stays the authority on connectivity.

- ``pins(target, at, rot, mirror)`` (Q1): sheet-absolute pin ends, pin names, body box and attached-text anchors
  from the bound SchLib bundle (an IR-2B ``Symbol``). Pin end = pin ``at`` + ``length`` along ``orientation``
  (the electrical end, as PinTerminalActions.ElectricalEndpoint reads it in Altium); ``mirrored`` is an X flip
  applied after the counter-clockwise rotation, as Altium places parts (SCH-LINT1B native readback;
  SHEET-DRAWING-PLAN-SPEC.md section d).
- ``Sheet.wire(from_=, via=[...], to=)`` (G2): resolves pin ends, refuses bad geometry with named findings,
  inserts the T vertex on a wire it ends on and emits a junction only at a three-arm T.
- ``Sheet.attach(kind, pin, ...)`` (G3): net label, power port, port or no-ERC marker at a pin end with its stub.

Units (H170): every coordinate and length is a ``Length`` or a string with a unit ("100mil", "2.54mm"); a bare
number is refused (BARE_LENGTH). Internally integer nm; ``Sheet.objects()`` writes plan/book objects in tcoord
(1 mil = 10000), exact or refused.
"""
from __future__ import annotations

import math
import re
from contextlib import contextmanager
from dataclasses import dataclass
from typing import Any, Iterable, Iterator

from ..etch_lengths import Length as _U1Length
from ..etch_lengths import LengthError, parse_length
from .core import _LENGTH_NM, DesignError, Part, Pin, Symbol

# ---------------------------------------------------------------- typed lengths

class Length(_U1Length):
    """``etch_lengths.Length`` (U1, H170): exact integer nm; ``Length.of("100mil")``. Refusals raise
    ``DesignError`` with the U1 codes (BARE_LENGTH, FLOAT_QUANTITY, LENGTH_SYNTAX, LENGTH_UNIT_UNKNOWN,
    QUANTITY_PRECISION, LENGTH_OUT_OF_RANGE)."""

    __slots__ = ()

    def __init__(self, nm: int):
        with _design_errors():
            super().__init__(nm)

    @classmethod
    def of(cls, value: Any) -> "Length":
        return length(value)

    def __add__(self, other: Any) -> "Length":
        return Length(self.nm + length(other).nm)

    def __sub__(self, other: Any) -> "Length":
        return Length(self.nm - length(other).nm)

    def __mul__(self, k: Any) -> "Length":
        with _design_errors():
            return Length(_U1Length.__mul__(self, k).nm)

    __rmul__ = __mul__

    def __neg__(self) -> "Length":
        return Length(-self.nm)


@contextmanager
def _design_errors() -> Iterator[None]:
    """U1 ``LengthError`` -> ``DesignError`` with the same code, so design sources see one error type."""
    try:
        yield
    except LengthError as e:
        raise DesignError(e.code, str(e)) from None


def length(value: Any, what: str = "length") -> Length:
    """Parse a typed length through ``etch_lengths.parse_length`` (U1): a string with a unit (nm, um, mm, mil, in)
    or a Length; bare ints and floats are refused with the U1 codes."""
    if isinstance(value, Length):
        return value
    with _design_errors():
        return Length(parse_length(value, what))


Point = tuple[int, int]  # nm, sheet-absolute

_TCOORD_PER_MIL = 10_000
_NM_PER_MIL = _LENGTH_NM["mil"]


def to_tcoord(v_nm: int) -> int:
    """nm -> Altium schematic tcoord (1 mil = 10000), exact or SCH_UNIT_UNREPRESENTABLE."""
    q, r = divmod(v_nm * _TCOORD_PER_MIL, _NM_PER_MIL)
    if r:
        raise DesignError("SCH_UNIT_UNREPRESENTABLE", f"{v_nm} nm is not a whole number of schematic tcoord")
    return q


def from_tcoord(v: int) -> int:
    q, r = divmod(v * _NM_PER_MIL, _TCOORD_PER_MIL)
    if r:  # pragma: no cover - 25400/10000 leaves no remainder for multiples of 25
        raise DesignError("SCH_UNIT_UNREPRESENTABLE", f"{v} tcoord is not a whole number of nm")
    return q


def point(x: "Length | str", y: "Length | str") -> Point:
    return (length(x, "x").nm, length(y, "y").nm)


# ---------------------------------------------------------------- Q1: pins of a placed symbol

_ROT = (0, 90, 180, 270)
_DIRS = {0: (1, 0), 90: (0, 1), 180: (-1, 0), 270: (0, -1)}
_SIDE_DIR = {"right": 0, "up": 90, "left": 180, "down": 270}
_DIR_SIDE = {v: k for k, v in _SIDE_DIR.items()}
_PORT_IO = ("input", "output", "bidirectional", "unspecified")
_POWER_STYLES = ("bar", "arrow", "wave", "power_gnd", "signal_gnd", "earth", "circle")
_TEXT_KINDS = ("designator", "parameter")
_GRAPHIC_KINDS = ("polyline", "line", "rectangle")


def _orientation(text: Any) -> int:
    m = re.match(r"^\s*(0|90|180|270)\s*Degrees\s*$", str(text))
    if not m:
        raise DesignError("SCH_ROTATION", f"pin orientation {text!r} is not one of 0/90/180/270 Degrees")
    return int(m.group(1))


def _rotation(rot: Any) -> int:
    if isinstance(rot, bool) or not isinstance(rot, int) or rot % 360 not in _ROT:
        raise DesignError("SCH_ROTATION", f"rotation {rot!r}: give an int in 0, 90, 180, 270 (counter-clockwise)")
    return rot % 360


def _xform(x: int, y: int, rot: int, mirror: bool) -> Point:
    """Symbol frame -> placed frame as Altium does it: counter-clockwise rotation first, then X flip (mirrored).

    A mirrored rot 90 part is therefore NOT a flip-then-rotate rot 90 part (that equals Altium's mirrored rot 270);
    SCH-LINT1B read 80/80 native pin ends that fit this order."""
    tx, ty = {0: (x, y), 90: (-y, x), 180: (-x, -y), 270: (y, -x)}[rot]
    return (-tx, ty) if mirror else (tx, ty)


def _xdir(orientation: int, rot: int, mirror: bool) -> int:
    dx, dy = _DIRS[orientation]
    tx, ty = _xform(dx, dy, rot, mirror)
    return next(k for k, v in _DIRS.items() if v == (tx, ty))


@dataclass(frozen=True)
class PinEnd:
    """One placed pin: ``end`` is the electrical end (wires attach here), ``base`` the body side, ``direction``
    the outward angle (0 right, 90 up, 180 left, 270 down), all sheet-absolute nm."""

    designator: str
    name: str
    end: Point
    base: Point
    direction: int
    owner: str


@dataclass(frozen=True)
class PlacedSymbol:
    """Q1 result. ``body`` = (xmin, ymin, xmax, ymax) of the graphic primitives; ``texts`` = designator/comment
    anchors with justification (no box: font metrics are Altium's; autoposition texts may move on rotation)."""

    owner: str
    symbol: Symbol
    at: Point
    rot: int
    mirror: bool
    pins: dict[str, PinEnd]
    body: tuple[int, int, int, int]
    texts: dict[str, dict[str, Any]]

    def pin(self, designator: str | int) -> PinEnd:
        try:
            return self.pins[str(designator)]
        except KeyError:
            raise DesignError("SCH_PIN_UNKNOWN", f"{self.owner}: symbol {self.symbol.name} has no pin "
                                                 f"{designator}") from None


def _sym_point(xy: Any, what: str) -> Point:
    if not isinstance(xy, (list, tuple)) or len(xy) != 2:
        raise DesignError("SCH_PRIMITIVE_UNKNOWN", f"{what}: expected an [x, y] pair, got {xy!r}")
    return (length(xy[0], what).nm, length(xy[1], what).nm)


def pins(target: "Part | Symbol", at: tuple[Any, Any], rot: int = 0, mirror: bool = False) -> PlacedSymbol:
    """Q1: pin ends, names, body box and text anchors of ``target`` placed at ``at`` (typed lengths)."""
    if isinstance(target, Part):
        sym, owner = target.symbol, target.address or target.ref or type(target).__name__
    else:
        sym, owner = target, getattr(target, "name", repr(target))
    if not isinstance(sym, Symbol):
        raise DesignError("SCH_NO_SYMBOL", f"{owner}: needs a bound Symbol (IR-2B) for geometry, got {sym!r}")
    if not isinstance(mirror, bool):
        raise DesignError("SCH_ROTATION", f"{owner}: mirror must be True or False")
    rot = _rotation(rot)
    if not isinstance(at, (tuple, list)) or len(at) != 2:
        raise DesignError("BARE_LENGTH", f"{owner}: at must be a typed (x, y) pair, got {at!r}")
    ox, oy = point(*at)
    found: dict[str, PinEnd] = {}
    texts: dict[str, dict[str, Any]] = {}
    xs: list[int] = []
    ys: list[int] = []

    def put(x: int, y: int) -> Point:
        tx, ty = _xform(x, y, rot, bool(mirror))
        return (ox + tx, oy + ty)

    for i, prim in enumerate(sym.spec.get("primitives", [])):
        kind = prim.get("kind")
        what = f"{sym.name} primitive {i} ({kind})"
        if kind == "pin":
            px, py = _sym_point(prim["at"], what)
            ln = length(prim["length"], what).nm
            o = _orientation(prim["orientation"])
            dx, dy = _DIRS[o]
            des = str(prim["designator"])
            if des in found:
                raise DesignError("SCH_PIN_UNKNOWN", f"{sym.name}: pin designator {des} appears twice")
            found[des] = PinEnd(des, str(prim.get("name", des)), put(px + dx * ln, py + dy * ln), put(px, py),
                                _xdir(o, rot, bool(mirror)), owner)
        elif kind in _TEXT_KINDS:
            key = "designator" if kind == "designator" else str(prim.get("name", kind)).lower()
            texts[key] = {"anchor": put(*_sym_point(prim["at"], what)), "justification": prim.get("justification"),
                          "autoposition": bool(prim.get("autoposition", False))}
        elif kind in _GRAPHIC_KINDS:
            if kind == "polyline":
                pts = [_sym_point(v, what) for v in prim["vertices"]]
            else:
                pts = [_sym_point(prim["at"], what), _sym_point(prim["corner"], what)]
            for p in pts:
                x, y = put(*p)
                xs.append(x)
                ys.append(y)
        elif kind == "arc":
            for p in _arc_extent(prim, what):
                x, y = put(*p)
                xs.append(x)
                ys.append(y)
        else:
            raise DesignError("SCH_PRIMITIVE_UNKNOWN", f"{what}: kind {kind!r} has no exact geometry here; "
                                                       "the body box would be a guess")
    body = (min(xs), min(ys), max(xs), max(ys)) if xs else (ox, oy, ox, oy)
    return PlacedSymbol(owner, sym, (ox, oy), rot, bool(mirror), found, body, texts)



def _arc_extent(prim: dict, what: str) -> list[Point]:
    """Points that bound a circular arc exactly: both ends plus every axis extreme inside the counter-clockwise
    sweep from start_angle_deg to end_angle_deg (a full circle when they are equal or 360 apart)."""
    if "at" not in prim or "radius" not in prim:
        raise DesignError("SCH_PRIMITIVE_UNKNOWN", f"{what}: arc needs at and radius for exact geometry; "
                                                   "the body box would be a guess")
    cx, cy = _sym_point(prim["at"], what)
    r = length(prim["radius"], what).nm
    try:
        a0, a1 = float(prim.get("start_angle_deg", 0)), float(prim.get("end_angle_deg", 360))
    except (TypeError, ValueError):
        raise DesignError("SCH_PRIMITIVE_UNKNOWN", f"{what}: arc angles must be numbers in degrees") from None
    start = a0 % 360
    sweep = (a1 - a0) % 360 or 360
    angles = [start, start + sweep] + [a for a in (0, 90, 180, 270, 360, 450, 540, 630) if start < a < start + sweep]
    return [(cx + round(r * math.cos(math.radians(a))), cy + round(r * math.sin(math.radians(a)))) for a in angles]

# ---------------------------------------------------------------- G2 + G3: a sheet under construction

def _finding(code: str, message: str) -> dict[str, Any]:
    return {"code": code, "message": message}


def _on_segment(p: Point, a: Point, b: Point) -> bool:
    """p strictly inside the orthogonal segment a-b."""
    if a[0] == b[0] == p[0]:
        return min(a[1], b[1]) < p[1] < max(a[1], b[1])
    if a[1] == b[1] == p[1]:
        return min(a[0], b[0]) < p[0] < max(a[0], b[0])
    return False


def _overlap(a: Point, b: Point, c: Point, d: Point) -> bool:
    """Two orthogonal segments collinear with a shared stretch of positive length."""
    if a[0] == b[0] == c[0] == d[0]:
        lo, hi = max(min(a[1], b[1]), min(c[1], d[1])), min(max(a[1], b[1]), max(c[1], d[1]))
        return hi > lo
    if a[1] == b[1] == c[1] == d[1]:
        lo, hi = max(min(a[0], b[0]), min(c[0], d[0])), min(max(a[0], b[0]), max(c[0], d[0]))
        return hi > lo
    return False


class Sheet:
    """One schematic sheet the LLM draws. Objects come out in plan/book form via ``objects()``."""

    def __init__(self, name: str, *, grid: "Length | str" = "100mil", doc: str | None = None,
                 format: str = "A4", orientation: str = "landscape"):
        self.name = name
        self.doc = doc or f"{name.capitalize()}.SchDoc"  # SchDoc file name in the book
        self.format, self.orientation = format, orientation
        self.sheet_symbols: list[dict[str, Any]] = []  # child-sheet blocks (nm geometry); compile fills file names
        self.grid = length(grid, "grid").nm
        if self.grid <= 0:
            raise DesignError("SCH_OFF_GRID", "grid must be positive")
        self.symbols: dict[str, PlacedSymbol] = {}
        self._by_part: dict[int, PlacedSymbol] = {}
        self._parts: dict[str, Part | Symbol] = {}
        self.wires: list[list[Point]] = []
        self.junctions: list[Point] = []
        self.items: list[dict[str, Any]] = []  # labels, power ports, ports, no-ERC (nm geometry)
        self._seq: dict[str, int] = {}

    # -- placement -------------------------------------------------------------------------------------------
    def sheet_symbol(self, child: str, at: tuple[Any, Any], size: tuple[Any, Any],
                     entries: Iterable[dict[str, Any]] = ()) -> None:
        """Block for the child sheet with page key ``child`` (sheet entries: id, name, side, typed offset, io_type)."""
        if any(s["id"] == child for s in self.sheet_symbols):
            raise DesignError("SCH_PLACE_TWICE", f"sheet symbol {child} is already placed on sheet {self.name}")
        corner = point(*at)
        w, h = length(size[0], "sheet symbol width").nm, length(size[1], "sheet symbol height").nm
        if self._off_grid(corner) or self._off_grid((w, h)):
            raise DesignError("SCH_OFF_GRID", f"sheet symbol {child}: corner or size off the {self.grid} nm grid")
        rows = []
        for e in entries:
            row = dict(e)
            # SHEET-PORT2: Altium persists sheet entries on the left/right edges only (top/bottom fail live with
            # SHEET_ENTRY_SIDE_NOT_PROMOTED) and maps an unknown io_type silently to 0; refuse both here.
            if row.get("side") not in ("left", "right"):
                raise DesignError("SCH_SHEET_ENTRY", f"sheet symbol {child}: entry {row.get('id')} side "
                                                     f"{row.get('side')!r}: give side='left' or side='right'")
            if row.get("io_type") not in _PORT_IO:
                raise DesignError("SCH_SHEET_ENTRY", f"sheet symbol {child}: entry {row.get('id')} io_type "
                                                     f"{row.get('io_type')!r}: give io_type='input', 'output', "
                                                     f"'bidirectional' or 'unspecified'")
            row["offset"] = length(row.get("offset"), f"sheet entry {row.get('id')} offset").nm
            rows.append(row)
        self.sheet_symbols.append({"id": child, "at": corner, "size": (w, h), "entries": rows})

    def place(self, part: "Part | Symbol", at: tuple[Any, Any], rot: int = 0, mirror: bool = False) -> PlacedSymbol:
        placed = pins(part, at, rot, mirror)
        key = placed.owner
        if key in self.symbols:
            raise DesignError("SCH_PLACE_TWICE", f"{key} is already placed on sheet {self.name}")
        bad = [p for p in [placed.at] + [pe.end for pe in placed.pins.values()] if self._off_grid(p)]
        if bad:
            raise DesignError("SCH_OFF_GRID", f"{key}: origin or pin ends off the {self.grid} nm grid: {bad[:3]}")
        self.symbols[key] = placed
        self._parts[key] = part
        self._by_part[id(part)] = placed
        return placed

    def end(self, ref: "Pin | PinEnd | tuple[Any, Any]") -> Point:
        """Resolve a pin (core Pin of a placed Part), a PinEnd or a typed (x, y) to a sheet point in nm."""
        if isinstance(ref, PinEnd):
            return ref.end
        if isinstance(ref, Pin):
            placed = self._by_part.get(id(ref.part))
            if placed is None:
                raise DesignError("SCH_NOT_PLACED", f"{ref!r}: its part is not placed on sheet {self.name}")
            return placed.pin(ref.number).end
        if isinstance(ref, tuple) and len(ref) == 2:
            return point(*ref)
        raise DesignError("SCH_NOT_PLACED", f"cannot resolve {ref!r} to a point; give a Pin, PinEnd or (x, y)")

    def _pin_end_of(self, ref: Any) -> PinEnd | None:
        if isinstance(ref, PinEnd):
            return ref
        if isinstance(ref, Pin):
            placed = self._by_part.get(id(ref.part))
            return placed.pin(ref.number) if placed else None
        return None

    def _off_grid(self, p: Point) -> bool:
        return p[0] % self.grid != 0 or p[1] % self.grid != 0

    def _pin_ends(self) -> set[Point]:
        return {pe.end for s in self.symbols.values() for pe in s.pins.values()}

    def _item_points(self) -> set[Point]:
        return {it["at"] for it in self.items if it["kind"] in ("power_port", "port", "no_erc")}

    def _arms(self, p: Point) -> int:
        n = 0
        for w in self.wires:
            for i, v in enumerate(w):
                if v == p:
                    n += 1 if i in (0, len(w) - 1) else 2
            for a, b in zip(w, w[1:]):
                if _on_segment(p, a, b):
                    n += 2
        return n

    # -- G2 --------------------------------------------------------------------------------------------------
    def wire(self, from_: Any, to: Any, via: Iterable[tuple[Any, Any]] = ()) -> list[Point]:
        """G2: one wire from ``from_`` along the caller's ``via`` corners to ``to``; refuses with findings."""
        pts = [self.end(from_)] + [point(*v) for v in via] + [self.end(to)]
        findings: list[dict[str, Any]] = []
        for p in pts:
            if self._off_grid(p):
                findings.append(_finding("SCH_OFF_GRID", f"vertex {p} nm is off the {self.grid} nm grid"))
        for a, b in zip(pts, pts[1:]):
            if a == b:
                findings.append(_finding("SCH_WIRE_ZERO_SEGMENT", f"zero-length segment at {a}"))
            elif a[0] != b[0] and a[1] != b[1]:
                findings.append(_finding("SCH_WIRE_NOT_ORTHOGONAL", f"segment {a} -> {b} is diagonal; add a corner"))
        if findings:
            raise DesignError("SCH_WIRE_REFUSED", f"wire on {self.name} refused", findings)
        # contacts the new wire must not pass through (spec rule 2: never through a terminal without ending there)
        hot = self._pin_ends() | self._item_points() | {w[0] for w in self.wires} | {w[-1] for w in self.wires}
        for a, b in zip(pts, pts[1:]):
            for h in sorted(hot):
                if _on_segment(h, a, b):
                    findings.append(_finding("SCH_WIRE_THROUGH_POINT", f"segment {a} -> {b} passes through the "
                                                                       f"contact {h} without ending there"))
            for w in self.wires:
                for c, d in zip(w, w[1:]):
                    if _overlap(a, b, c, d):
                        findings.append(_finding("SCH_WIRE_OVERLAP", f"segment {a} -> {b} overlaps the wire "
                                                                     f"segment {c} -> {d}"))
        for p in pts[1:-1]:  # corners touching another wire are ambiguous contacts
            if self._arms(p):
                findings.append(_finding("SCH_VERTEX_ON_WIRE", f"corner {p} touches an existing wire; end the "
                                                               "wire there instead"))
        if findings:
            raise DesignError("SCH_WIRE_REFUSED", f"wire on {self.name} refused", findings)
        # T vertices: an end landing inside another wire's segment becomes an explicit vertex of that wire
        splits: list[tuple[int, int, Point]] = []
        for p in {pts[0], pts[-1]}:
            for wi, w in enumerate(self.wires):
                for si, (a, b) in enumerate(zip(w, w[1:])):
                    if _on_segment(p, a, b):
                        splits.append((wi, si + 1, p))
        trial = [list(w) for w in self.wires]
        for wi, si, p in sorted(splits, key=lambda t: (t[0], -t[1])):
            trial[wi].insert(si, p)
        saved, self.wires = self.wires, trial + [pts]
        new_junctions = []
        for p in dict.fromkeys((pts[0], pts[-1])):
            arms = self._arms(p)
            if arms > 3:
                findings.append(_finding("SCH_X_JOIN", f"{arms} wire arms would meet at {p}; draw two offset T "
                                                       "joins"))
            elif arms == 3 and p not in self.junctions:
                new_junctions.append(p)
        if findings:
            self.wires = saved
            raise DesignError("SCH_WIRE_REFUSED", f"wire on {self.name} refused", findings)
        self.junctions.extend(new_junctions)
        return pts

    # -- G3 --------------------------------------------------------------------------------------------------
    def attach(self, kind: str, pin: Any, *, net: Any = None, stub: "Length | str | None" = None,
               side: str | None = None, jog: "Length | str | None" = None, style: str | None = None,
               io: str = "bidirectional", width: "Length | str" = "800mil") -> dict[str, Any]:
        """G3: put a ``label``, ``power`` port, ``port`` or ``no_erc`` marker at a pin end.

        The stub leaves the pin outward; ``side`` (left/right/up/down) turns it after ``jog`` (default 2 grid)
        when it is perpendicular to the pin; pointing back into the body is refused. A port faces left or right
        only (the plan core's port sides): on an up/down pin give ``side='left'`` or ``side='right'``. A label sits on a wire
        vertex one grid from the stub's low end (spec line 72); power ports and ports sit at the stub end facing
        along it. ``stub`` defaults: label = text estimate (70 mil per character + 200 mil, rounded up to the
        grid, as BENCH1's gen_book), power/port = 2 grid.
        """
        if kind not in ("label", "power", "port", "no_erc"):
            raise DesignError("SCH_ATTACH", f"attach kind {kind!r}: use label, power, port or no_erc")
        pe = self._pin_end_of(pin)
        if pe is None:
            raise DesignError("SCH_NOT_PLACED", f"attach needs a pin of a placed part, got {pin!r}")
        if kind == "no_erc":
            if stub is not None or side is not None or net is not None:
                raise DesignError("SCH_ATTACH", "no_erc sits on the pin end itself: no stub, side or net")
            if pe.end in self._item_points() or self._arms(pe.end):
                raise DesignError("SCH_ATTACH", f"no_erc at {pe.end}: the pin end is already connected")
            item = {"kind": "no_erc", "at": pe.end}
            self.items.append(item)
            return item
        name = getattr(net, "name", net)
        if not isinstance(name, str) or not name:
            raise DesignError("SCH_ATTACH", f"attach {kind}: needs a net name (str or named Net), got {net!r}")
        # SHEET-PORT3: Altium does not join a port and a same-name net label on one sheet, and attach always
        # draws a fresh stub, so the pair would be two nets (validate-sheet-plan: PORT_LABEL_SAME_NAME)
        clash = {"label": ("port", "name"), "port": ("net_label", "net")}.get(kind)
        if clash and any(i.get("kind") == clash[0] and i.get(clash[1]) == name for i in self.items):
            raise DesignError("SCH_PORT_LABEL_SAME_NAME", f"sheet {self.name}: {kind} {name} would share its name with a "
                                                          f"{clash[0]} on this sheet; Altium does not join a port and a "
                                                          f"net label by name on one sheet: wire to the existing port "
                                                          f"or use the one port")
        # SHEET-PORT1: enums as the plan core accepts them (SheetDrawingPlanCore.ValidateObjectShape)
        if kind == "port" and io not in _PORT_IO:
            raise DesignError("SCH_ATTACH", f"port {name}: io {io!r} is not one of {', '.join(_PORT_IO)}")
        if kind == "power" and style is not None and style not in _POWER_STYLES:
            raise DesignError("SCH_ATTACH", f"power {name}: style {style!r} is not one of {', '.join(_POWER_STYLES)}")
        out = pe.direction
        if side is not None and side not in _SIDE_DIR:
            raise DesignError("SCH_ATTACH", f"side {side!r}: use left, right, up or down")
        final = out if side is None else _SIDE_DIR[side]
        if final == (out + 180) % 360:
            raise DesignError("SCH_ATTACH", f"side {side} points back into the body of {pe.owner}")
        if kind == "port" and final in (90, 270):
            raise DesignError("SCH_ATTACH", f"sheet {self.name}: port {name} at {pe.owner} pin {pe.designator} "
                                            f"would face {_DIR_SIDE[final]}; ports face left or right only: "
                                            f"give side='left' or side='right'")
        if kind == "label":
            default = -(-(_NM_PER_MIL * (70 * len(name) + 200)) // self.grid) * self.grid
        else:
            default = 2 * self.grid
        run = length(stub, "stub").nm if stub is not None else default
        if run <= 0:
            raise DesignError("SCH_ATTACH", "stub must be positive")
        path = [pe.end]
        if final != out:
            j = length(jog, "jog").nm if jog is not None else 2 * self.grid
            dx, dy = _DIRS[out]
            path.append((pe.end[0] + dx * j, pe.end[1] + dy * j))
        dx, dy = _DIRS[final]
        tip = (path[-1][0] + dx * run, path[-1][1] + dy * run)
        if kind == "label":
            if run < 2 * self.grid:
                raise DesignError("SCH_ATTACH", "a label stub needs at least 2 grid (label on an inner vertex)")
            low = path[-1] if final in (0, 90) else tip  # text runs right/up from the stub's low end
            sx, sy = (1, 0) if final in (0, 180) else (0, 1)
            anchor = (low[0] + sx * self.grid, low[1] + sy * self.grid)
            pts = self.wire(self._typed(path[0]), self._typed(tip), via=[self._typed(p) for p in path[1:] + [anchor]])
            item = {"kind": "net_label", "net": name, "at": anchor, "rotation": 0 if final in (0, 180) else 90,
                    "wire": pts}
        else:
            self.wire(self._typed(path[0]), self._typed(tip), via=[self._typed(p) for p in path[1:]])
            if kind == "power":
                st = style or ("power_gnd" if name.upper() in ("GND", "VSS", "AGND", "DGND", "PGND") else "bar")
                item = {"kind": "power_port", "net": name, "style": st, "at": tip, "rotation": final}
            else:
                item = {"kind": "port", "name": name, "io_type": io, "at": tip, "side": _DIR_SIDE[final],
                        "width": length(width, "width").nm}
        self.items.append(item)
        return item

    @staticmethod
    def _typed(p: Point) -> tuple[Length, Length]:
        return (Length(p[0]), Length(p[1]))

    # -- output ----------------------------------------------------------------------------------------------
    def _id(self, prefix: str) -> str:
        self._seq[prefix] = self._seq.get(prefix, 0) + 1
        return f"{prefix}{self._seq[prefix]}"

    def objects(self, seq: dict[str, int] | None = None) -> list[dict[str, Any]]:
        """Plan/book objects in tcoord (SHEET-DRAWING-PLAN-SPEC.md section d); ids are per-kind counters.

        ``seq`` shares the counters across the pages of one book: Altium keeps object UniqueIds unique across a
        project, so a page that reused another page's ``P1``/``W1`` got fresh ids on save and failed readback
        (SHEET-PWR1). Without ``seq`` the counters start at 1 for this sheet alone."""
        self._seq = {} if seq is None else seq

        def P(p: Point) -> dict[str, int]:
            return {"x": to_tcoord(p[0]), "y": to_tcoord(p[1])}

        out: list[dict[str, Any]] = []
        for key in sorted(self.symbols):
            s, part = self.symbols[key], self._parts[key]
            o: dict[str, Any] = {"kind": "symbol", "id": key, "lib_ref": s.symbol.name, "at": P(s.at),
                                 "rotation": s.rot}
            if isinstance(part, Part):
                if part.ref:
                    o["designator"] = part.ref
                if part.comment or part.value is not None:
                    o["comment"] = str(part.comment if part.comment else part.value)
            if s.mirror:
                o["mirrored"] = True
            out.append(o)
        for b in self.sheet_symbols:
            out.append({"kind": "sheet_symbol", "id": b["id"], "at": P(b["at"]),
                        "size": {"w": to_tcoord(b["size"][0]), "h": to_tcoord(b["size"][1])}, "designator": b["id"],
                        "entries": [{**e, "offset": to_tcoord(e["offset"])} for e in b["entries"]]})
        for w in self.wires:
            out.append({"kind": "wire", "id": self._id("W"), "vertices": [P(v) for v in w]})
        for j in self.junctions:
            out.append({"kind": "junction", "at": P(j)})
        for it in self.items:
            if it["kind"] == "no_erc":
                out.append({"kind": "no_erc", "at": P(it["at"])})
            elif it["kind"] == "net_label":
                o = {"kind": "net_label", "id": self._id("L"), "net": it["net"], "at": P(it["at"])}
                if it["rotation"]:
                    o["rotation"] = it["rotation"]
                out.append(o)
            elif it["kind"] == "power_port":
                out.append({"kind": "power_port", "id": self._id("P"), "net": it["net"], "style": it["style"],
                            "at": P(it["at"]), "rotation": it["rotation"]})
            else:
                out.append({"kind": "port", "id": self._id("PT"), "name": it["name"], "io_type": it["io_type"],
                            "at": P(it["at"]), "side": it["side"], "width": to_tcoord(it["width"])})
        return out
