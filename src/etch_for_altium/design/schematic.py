"""Schematic helper tools for the LLM in the loop (1.9.0, H167/H168: SCH-TOOLS2 = Q1 + G2 + G3).

Helpers, not a drawer: the caller chooses every symbol position and every wire path; these functions remove the
coordinate arithmetic and refuse drawings that break SHEET-DRAWING-PLAN-SPEC.md (lines 44-71: contact only at
on-grid endpoints/vertices, T joins only, no X joins, never through a terminal; line 72: a net label sits on a
wire vertex). Altium's compile stays the authority on connectivity.

- ``pins(target, at, rot, mirror)`` (Q1): sheet-absolute pin ends, pin names, body box and attached-text anchors
  from the bound SchLib bundle (an IR-2B ``Symbol``). Pin end = pin ``at`` + ``length`` along ``orientation``
  (the electrical end, as PinTerminalActions.ElectricalEndpoint reads it in Altium); ``mirrored`` is an X flip
  applied before the counter-clockwise rotation (SHEET-DRAWING-PLAN-SPEC.md section d).
- ``Sheet.wire(from_=, via=[...], to=)`` (G2): resolves pin ends, refuses bad geometry with named findings,
  inserts the T vertex on a wire it ends on and emits a junction only at a three-arm T.
- ``Sheet.attach(kind, pin, ...)`` (G3): net label, power port, port or no-ERC marker at a pin end with its stub.

Units (H170): every coordinate and length is a ``Length`` or a string with a unit ("100mil", "2.54mm"); a bare
number is refused (BARE_LENGTH). Internally integer nm; ``Sheet.objects()`` writes plan/book objects in tcoord
(1 mil = 10000), exact or refused.
"""
from __future__ import annotations

import re
from dataclasses import dataclass
from decimal import Decimal, InvalidOperation
from typing import Any, Iterable

from .core import _LENGTH_NM, DesignError, Part, Pin, Symbol, _reject_float

# ---------------------------------------------------------------- typed lengths

_LEN_RE = re.compile(r"^\s*([+-]?[0-9]+(?:\.[0-9]+)?)\s*(nm|um|mm|mil|in)\s*$")


class Length:
    """An exact length in integer nm. Build it from a string with a unit: ``Length.of("100mil")``."""

    __slots__ = ("nm",)

    def __init__(self, nm: int):
        if isinstance(nm, bool) or not isinstance(nm, int):
            raise DesignError("BARE_LENGTH", f"Length(nm) needs an int nm, got {nm!r}")
        self.nm = nm

    @classmethod
    def of(cls, value: "Length | str") -> "Length":
        return length(value)

    def __add__(self, other: "Length") -> "Length":
        return Length(self.nm + length(other).nm)

    def __sub__(self, other: "Length") -> "Length":
        return Length(self.nm - length(other).nm)

    def __mul__(self, k: int) -> "Length":
        if isinstance(k, bool) or not isinstance(k, int):
            raise DesignError("BARE_LENGTH", f"a Length scales by an int only, got {k!r}")
        return Length(self.nm * k)

    __rmul__ = __mul__

    def __neg__(self) -> "Length":
        return Length(-self.nm)

    def __eq__(self, other: object) -> bool:
        return isinstance(other, Length) and other.nm == self.nm

    def __hash__(self) -> int:
        return hash(("Length", self.nm))

    def __repr__(self) -> str:
        return f"Length({self.nm}nm)"


def length(value: "Length | str", what: str = "length") -> Length:
    """Parse a typed length. Strings need a unit (nm, um, mm, mil, in); bare ints and floats are refused."""
    if isinstance(value, Length):
        return value
    _reject_float(value, what)
    if isinstance(value, str):
        m = _LEN_RE.match(value)
        if not m:
            raise DesignError("BARE_LENGTH", f"{what}: {value!r} needs a number with a unit (nm, um, mm, mil, in)")
        try:
            d = Decimal(m.group(1)) * _LENGTH_NM[m.group(2)]
        except InvalidOperation:  # pragma: no cover - regex guarantees a number
            raise DesignError("BARE_LENGTH", f"{what}: {value!r} is not a number") from None
        if d != d.to_integral_value():
            raise DesignError("QUANTITY_PRECISION", f"{what}: {value!r} is not a whole number of nm")
        return Length(int(d))
    raise DesignError("BARE_LENGTH", f"{what}: {value!r} has no unit; give a string such as '100mil' or a Length")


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
    """Symbol frame -> rotated frame: X flip first (mirrored), then counter-clockwise rotation."""
    if mirror:
        x = -x
    return {0: (x, y), 90: (-y, x), 180: (-x, -y), 270: (y, -x)}[rot]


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
        else:
            raise DesignError("SCH_PRIMITIVE_UNKNOWN", f"{what}: kind {kind!r} has no exact geometry here; "
                                                       "the body box would be a guess")
    body = (min(xs), min(ys), max(xs), max(ys)) if xs else (ox, oy, ox, oy)
    return PlacedSymbol(owner, sym, (ox, oy), rot, bool(mirror), found, body, texts)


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

    def __init__(self, name: str, *, grid: "Length | str" = "100mil"):
        self.name = name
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
        when it is perpendicular to the pin; pointing back into the body is refused. A label sits on a wire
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
        out = pe.direction
        if side is not None and side not in _SIDE_DIR:
            raise DesignError("SCH_ATTACH", f"side {side!r}: use left, right, up or down")
        final = out if side is None else _SIDE_DIR[side]
        if final == (out + 180) % 360:
            raise DesignError("SCH_ATTACH", f"side {side} points back into the body of {pe.owner}")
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

    def objects(self) -> list[dict[str, Any]]:
        """Plan/book objects in tcoord (SHEET-DRAWING-PLAN-SPEC.md section d); ids are per-kind counters."""
        self._seq = {}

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
