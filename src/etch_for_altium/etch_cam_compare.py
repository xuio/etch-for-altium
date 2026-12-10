"""``etch cam compare``: netlist compare of copper against the board's pads (a CAM-style open/short check).

Copper comes from one of two places:

* ``--fab DIR``: the board's fabrication package (RS-274X Gerber copper layers + Excellon NC drill), as written by
  Altium's Gerber and NC Drill outputs (``etch outputs``). This is the copper a fabricator builds.
* otherwise the board's own copper database: one read-only ``pcb.copper.inspect`` result (pads, vias, tracks, arcs,
  poured polygon pieces, copper regions and fills).

The reference netlist is the board's pads (designator, pin, net, position, copper layers) from the same
``pcb.copper.inspect`` result, or an IPC-D-356 / 356A file (``--ipc356``).

Method (no Altium, pure Python + Pillow): every copper layer is rasterised in drawing order (Gerber dark/clear
polarity is honoured, so pour cut-outs separate copper), runs of copper pixels are labelled into connected islands
(8-connected), plated holes and vias join the islands they touch on every layer, and each reference pad is located
in the islands under it. Then, per net: one island = matched; two or more = open; an island reached by pads of two
or more nets = short; a pad with no copper under it = unconnected. Copper islands no pad reaches are listed as
floating (information, not a difference). Gaps narrower than two pixels may be lost (``resolution_mm``, default
0.02 mm).

Principle (as the other copper queries): never a confident wrong answer. Anything that could hide or invent copper
(unsupported Gerber constructs, plane layers, a fab package that does not line up with the board, a coarse raster)
is an ``indeterminate_reasons`` entry. Output names files by base name and SHA-256 only (no directories).
"""
from __future__ import annotations

import ast
import bisect
import hashlib
import json
import math
import operator
import re
from pathlib import Path
from typing import Any, Callable, Iterable

SCHEMA = "org.etch.cam-netlist-compare"
VERSION = "1.0.0"
RESOLUTION_MM = 0.02
MAX_RESOLUTION_MM = 0.05          # coarser than this cannot separate typical 0.1 mm gaps: indeterminate
MAX_PIXELS = 48_000_000           # per layer; above it the resolution is coarsened (warning)
MARGIN_MM = 0.5
ALIGN_SHARE = 0.9                 # share of reference pads that must land on fab copper for a usable alignment
SHOWN = 50                        # rows listed per section (counts are always complete)
EXIT_MATCH, EXIT_DIFFERENCES, EXIT_USAGE, EXIT_INDETERMINATE = 0, 1, 2, 3


class CamError(ValueError):
    pass


# ----------------------------------------------------------------------------------------------- shapes

# A shape is ("poly", [(x, y), ...]) | ("disc", x, y, r) | ("stroke", x1, y1, x2, y2, r) | ("group", [(shape, dark), ...])
# in mm. An op is (shape, dark: bool). Groups are rendered into their own mask first (macro exposure off, pour holes).

def _bbox(shape: tuple) -> tuple[float, float, float, float]:
    kind = shape[0]
    if kind == "poly":
        xs, ys = [p[0] for p in shape[1]], [p[1] for p in shape[1]]
        return min(xs), min(ys), max(xs), max(ys)
    if kind == "disc":
        _, x, y, r = shape
        return x - r, y - r, x + r, y + r
    if kind == "stroke":
        _, x1, y1, x2, y2, r = shape
        return min(x1, x2) - r, min(y1, y2) - r, max(x1, x2) + r, max(y1, y2) + r
    boxes = [_bbox(s) for s, _ in shape[1]] or [(0.0, 0.0, 0.0, 0.0)]
    return min(b[0] for b in boxes), min(b[1] for b in boxes), max(b[2] for b in boxes), max(b[3] for b in boxes)


def _rot(x: float, y: float, degrees: float) -> tuple[float, float]:
    if not degrees:
        return x, y
    a = math.radians(degrees)
    return x * math.cos(a) - y * math.sin(a), x * math.sin(a) + y * math.cos(a)


def _rect(cx: float, cy: float, w: float, h: float, degrees: float = 0.0) -> tuple:
    corners = [(-w / 2, -h / 2), (w / 2, -h / 2), (w / 2, h / 2), (-w / 2, h / 2)]
    return ("poly", [(cx + px, cy + py) for px, py in (_rot(x, y, degrees) for x, y in corners)])


def _hull(points: list[tuple[float, float]]) -> list[tuple[float, float]]:
    pts = sorted(set(points))
    if len(pts) <= 2:
        return pts

    def cross(o, a, b):
        return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])
    lower: list = []
    for p in pts:
        while len(lower) >= 2 and cross(lower[-2], lower[-1], p) <= 0:
            lower.pop()
        lower.append(p)
    upper: list = []
    for p in reversed(pts):
        while len(upper) >= 2 and cross(upper[-2], upper[-1], p) <= 0:
            upper.pop()
        upper.append(p)
    return lower[:-1] + upper[:-1]


def _translate(shape: tuple, dx: float, dy: float, degrees: float = 0.0) -> tuple:
    """Rotate about the origin, then move."""
    kind = shape[0]
    if kind == "poly":
        return ("poly", [(x + dx, y + dy) for x, y in (_rot(px, py, degrees) for px, py in shape[1])])
    if kind == "disc":
        x, y = _rot(shape[1], shape[2], degrees)
        return ("disc", x + dx, y + dy, shape[3])
    if kind == "stroke":
        x1, y1 = _rot(shape[1], shape[2], degrees)
        x2, y2 = _rot(shape[3], shape[4], degrees)
        return ("stroke", x1 + dx, y1 + dy, x2 + dx, y2 + dy, shape[5])
    return ("group", [(_translate(s, dx, dy, degrees), d) for s, d in shape[1]])


def arc_points(x1: float, y1: float, x2: float, y2: float, cx: float, cy: float, clockwise: bool, tol: float) -> list[tuple[float, float]]:
    """Chord points of a circular arc from (x1, y1) to (x2, y2) about (cx, cy), sagitta <= tol; excludes the start."""
    r = math.hypot(x1 - cx, y1 - cy)
    a1, a2 = math.atan2(y1 - cy, x1 - cx), math.atan2(y2 - cy, x2 - cx)
    sweep = (a1 - a2) if clockwise else (a2 - a1)
    sweep %= 2 * math.pi
    if sweep < 1e-9:
        sweep = 2 * math.pi
    step = 2 * math.acos(max(-1.0, 1 - tol / r)) if r > tol else math.pi / 2
    n = max(1, math.ceil(sweep / max(step, 1e-3)))
    sign = -1 if clockwise else 1
    points = [(cx + r * math.cos(a1 + sign * sweep * i / n), cy + r * math.sin(a1 + sign * sweep * i / n)) for i in range(1, n)]
    return points + [(x2, y2)]


# ----------------------------------------------------------------------------------------------- Gerber (RS-274X)

_OPS = {ast.Add: operator.add, ast.Sub: operator.sub, ast.Mult: operator.mul, ast.Div: operator.truediv}


def _expr(text: str, variables: dict[int, float]) -> float:
    """Aperture-macro arithmetic: numbers, $n, + - x / and parentheses (no names, no calls)."""
    source = re.sub(r"\$(\d+)", lambda m: repr(float(variables.get(int(m.group(1)), 0.0))), text.strip()).replace("x", "*").replace("X", "*")

    def walk(node: ast.AST) -> float:
        if isinstance(node, ast.Expression):
            return walk(node.body)
        if isinstance(node, ast.Constant) and isinstance(node.value, (int, float)):
            return float(node.value)
        if isinstance(node, ast.BinOp) and type(node.op) in _OPS:
            return _OPS[type(node.op)](walk(node.left), walk(node.right))
        if isinstance(node, ast.UnaryOp) and isinstance(node.op, (ast.USub, ast.UAdd)):
            value = walk(node.operand)
            return -value if isinstance(node.op, ast.USub) else value
        raise CamError(f"unsupported aperture-macro expression {text!r}")
    return walk(ast.parse(source or "0", mode="eval"))


class Gerber:
    """One parsed copper Gerber: ops in drawing order (mm) + what could make it wrong."""

    def __init__(self, text: str, name: str = "", tol: float = RESOLUTION_MM / 2):
        self.name, self.tol = name, tol
        self.ops: list[tuple[tuple, bool]] = []
        self.reasons: list[str] = []
        self.notes: list[str] = []
        self.physical_order: int | None = None
        self.function: str | None = None
        self.negative = False
        self._fmt = ("L", 2, 5, 2, 5)
        self._unit = 25.4
        self._apertures: dict[int, tuple[str, list[float]]] = {}
        self._macros: dict[str, list[str]] = {}
        self._parse(text)

    def _reason(self, text: str) -> None:
        text = f"{self.name}: {text}" if self.name else text
        if text not in self.reasons:
            self.reasons.append(text)

    def _num(self, value: str, axis: str) -> float:
        if "." in value:
            return float(value) * self._unit
        zeros, xi, xd, yi, yd = self._fmt
        integer, decimals = (xi, xd) if axis in "XI" else (yi, yd)
        sign = -1.0 if value.startswith("-") else 1.0
        digits = value.lstrip("+-")
        if zeros == "T":
            digits = digits.ljust(integer + decimals, "0")
        return sign * int(digits or "0") / 10 ** decimals * self._unit

    # -- aperture shapes (centred at the origin, mm)
    def _aperture(self, code: int) -> tuple | None:
        entry = self._apertures.get(code)
        if entry is None:
            self._reason(f"aperture D{code} is used but not defined")
            return None
        kind, params = entry
        u = self._unit
        if kind == "C":
            if len(params) > 1 and params[1]:
                self.notes.append(f"aperture D{code} has a hole: the hole is ignored (copper taken as solid)")
            return ("disc", 0.0, 0.0, params[0] * u / 2)
        if kind == "R":
            return _rect(0.0, 0.0, params[0] * u, params[1] * u)
        if kind == "O":
            w, h = params[0] * u, params[1] * u
            if w >= h:
                return ("stroke", -(w - h) / 2, 0.0, (w - h) / 2, 0.0, h / 2)
            return ("stroke", 0.0, -(h - w) / 2, 0.0, (h - w) / 2, w / 2)
        if kind == "P":
            d, n = params[0] * u, int(params[1])
            rotation = params[2] if len(params) > 2 else 0.0
            return ("poly", [_rot(d / 2 * math.cos(2 * math.pi * i / n), d / 2 * math.sin(2 * math.pi * i / n), rotation) for i in range(n)])
        return self._macro(kind, params, code)

    def _macro(self, name: str, params: list[float], code: int) -> tuple | None:
        body = self._macros.get(name)
        if body is None:
            self._reason(f"aperture D{code} uses unknown template {name!r}")
            return None
        variables = {i + 1: v for i, v in enumerate(params)}
        parts: list[tuple[tuple, bool]] = []
        u = self._unit
        for line in body:
            line = line.strip()
            if not line or line.startswith("0"):
                continue
            assign = re.match(r"^\$(\d+)\s*=(.*)$", line)
            if assign:
                variables[int(assign.group(1))] = _expr(assign.group(2), variables)
                continue
            fields = [f for f in line.split(",")]
            try:
                prim = int(fields[0])
                v = [_expr(f, variables) for f in fields[1:]]
            except (ValueError, CamError) as exc:
                self._reason(f"aperture template {name!r}: {exc}")
                return None
            if prim == 1:
                exposure, dia, cx, cy = v[0], v[1] * u, v[2] * u, v[3] * u
                shape = _translate(("disc", cx, cy, dia / 2), 0, 0, v[4] if len(v) > 4 else 0.0)
            elif prim == 4:
                exposure, n = v[0], int(v[1])
                pts = [(v[2 + 2 * i] * u, v[3 + 2 * i] * u) for i in range(n + 1)]
                shape = _translate(("poly", pts), 0, 0, v[4 + 2 * n] if len(v) > 4 + 2 * n else 0.0)
            elif prim == 5:
                exposure, n, cx, cy, dia = v[0], int(v[1]), v[2] * u, v[3] * u, v[4] * u
                rotation = v[5] if len(v) > 5 else 0.0
                shape = _translate(("poly", [(cx + dia / 2 * math.cos(2 * math.pi * i / n), cy + dia / 2 * math.sin(2 * math.pi * i / n)) for i in range(n)]), 0, 0, rotation)
            elif prim in (2, 20):
                exposure, width, x1, y1, x2, y2 = v[0], v[1] * u, v[2] * u, v[3] * u, v[4] * u, v[5] * u
                length = math.hypot(x2 - x1, y2 - y1) or 1e-9
                nx, ny = -(y2 - y1) / length * width / 2, (x2 - x1) / length * width / 2
                shape = _translate(("poly", [(x1 + nx, y1 + ny), (x2 + nx, y2 + ny), (x2 - nx, y2 - ny), (x1 - nx, y1 - ny)]), 0, 0, v[6] if len(v) > 6 else 0.0)
            elif prim == 21:
                exposure = v[0]
                shape = _translate(_rect(v[3] * u, v[4] * u, v[1] * u, v[2] * u), 0, 0, v[5] if len(v) > 5 else 0.0)
            elif prim == 7:
                cx, cy, outer = v[0] * u, v[1] * u, v[2] * u
                self._reason(f"aperture template {name!r} uses a thermal primitive: modelled as a solid disc (its gaps may hide an open)")
                exposure, shape = 1.0, ("disc", cx, cy, outer / 2)
            else:
                self._reason(f"aperture template {name!r} uses primitive {prim}, not supported")
                return None
            parts.append((shape, exposure >= 0.5))
        if not parts:
            return None
        return parts[0][0] if len(parts) == 1 and parts[0][1] else ("group", parts)

    def _parse(self, text: str) -> None:
        x = y = 0.0
        aperture: int | None = None
        mode, quadrant, dark, region = "G01", "G75", True, False
        contour: list[tuple[float, float]] = []

        def close_contour() -> None:
            nonlocal contour
            if len(contour) >= 3:
                self.ops.append((("poly", contour), dark))
            contour = []

        def interpolate(nx: float, ny: float, i: float, j: float) -> list[tuple[float, float]]:
            if mode == "G01":
                return [(nx, ny)]
            if quadrant != "G75":
                self._reason("single-quadrant arcs (G74) are not supported")
                return [(nx, ny)]
            return arc_points(x, y, nx, ny, x + i, y + j, mode == "G02", self.tol)

        pos = 0
        length = len(text)
        while pos < length:
            if text[pos] in " \t\r\n":
                pos += 1
                continue
            if text[pos] == "%":
                end = text.find("%", pos + 1)
                if end < 0:
                    self._reason("unterminated extended command")
                    break
                block = text[pos + 1:end]
                pos = end + 1
                commands = [c.strip() for c in block.split("*") if c.strip()]
                if commands and commands[0].startswith("AM"):
                    self._macros[commands[0][2:]] = commands[1:]
                    continue
                for command in commands:
                    head = command[:2]
                    if head == "FS":
                        m = re.match(r"FS([LTD]?)([AI])X(\d)(\d)Y(\d)(\d)", command)
                        if not m:
                            self._reason(f"format {command!r} not understood")
                            continue
                        if m.group(2) == "I":
                            self._reason("incremental coordinates are not supported")
                        self._fmt = (m.group(1) or "L", int(m.group(3)), int(m.group(4)), int(m.group(5)), int(m.group(6)))
                    elif head == "MO":
                        self._unit = 25.4 if command[2:4] == "IN" else 1.0
                    elif head == "AD":
                        m = re.match(r"ADD(\d+)([A-Za-z_.$][\w.$-]*?)(?:,(.*))?$", command)
                        if not m:
                            self._reason(f"aperture definition {command!r} not understood")
                            continue
                        params = [float(p) for p in (m.group(3) or "").split("X") if p.strip()]
                        self._apertures[int(m.group(1))] = (m.group(2), params)
                    elif head == "LP":
                        dark = command[2:3] != "C"
                    elif head == "IP":
                        self.negative = command[2:5] == "NEG"
                        if self.negative:
                            self._reason("negative image (plane layer): its copper is everything not drawn, not modelled")
                    elif head == "TF":
                        m = re.match(r"TF\.FileFunction,([^,*]+)(?:,([^,*]+))?", command)
                        if m:
                            self.function = ",".join(g for g in m.groups() if g)
                    elif head in ("SR",):
                        if command not in ("SR", "SRX1Y1I0J0", "SRX1Y1I0.0J0.0"):
                            self._reason("step and repeat (SR) is not supported")
                    elif head in ("LM", "LR", "LS"):
                        if command not in ("LMN", "LR0", "LR0.0", "LS1", "LS1.0"):
                            self._reason(f"aperture transformation {command!r} is not supported")
                    elif head == "AB":
                        self._reason("block apertures (AB) are not supported")
                    elif head in ("MI", "OF", "SF", "IR") and not re.fullmatch(r"(MIA0B0|OFA0B0|OFA0.0B0.0|SFA1B1|SFA1.0B1.0|IR0)", command):
                        self._reason(f"image transformation {command!r} is not supported")
                continue
            end = text.find("*", pos)
            if end < 0:
                break
            word = text[pos:end].strip()
            pos = end + 1
            if not word:
                continue
            if word.startswith("G04"):
                m = re.search(r"Layer_Physical_Order=(\d+)", word)
                if m:
                    self.physical_order = int(m.group(1))
                # Altium marks a negative plane layer with the X2 attribute in a comment
                # ("G04 #@! TF.FilePolarity,Negative*") instead of %IPNEG*%.
                if re.search(r"TF\.FilePolarity,Negative", word) and not self.negative:
                    self.negative = True
                    self._reason("negative image (plane layer): its copper is everything not drawn, not modelled")
                continue
            if word.startswith(("M02", "M00", "M01")):
                break
            codes = re.findall(r"([GXYIJD])([+-]?[\d.]+)", word)
            nx, ny, i, j, d = x, y, 0.0, 0.0, None
            for letter, value in codes:
                if letter == "G":
                    g = f"G{int(value):02d}"
                    if g in ("G01", "G02", "G03"):
                        mode = g
                    elif g in ("G74", "G75"):
                        quadrant = g
                    elif g == "G36":
                        region, contour = True, []
                    elif g == "G37":
                        close_contour()
                        region = False
                    elif g == "G70":
                        self._unit = 25.4
                    elif g == "G71":
                        self._unit = 1.0
                    elif g == "G91":
                        self._reason("incremental coordinates (G91) are not supported")
                elif letter == "X":
                    nx = self._num(value, "X")
                elif letter == "Y":
                    ny = self._num(value, "Y")
                elif letter == "I":
                    i = self._num(value, "I")
                elif letter == "J":
                    j = self._num(value, "J")
                elif letter == "D":
                    d = int(float(value))
            if d is not None and d >= 10:
                aperture = d
                continue
            if d is None and any(letter in "XY" for letter, _ in codes):
                d = 1  # deprecated modal D01
            if d == 1:
                points = interpolate(nx, ny, i, j)
                if region:
                    if not contour:
                        contour = [(x, y)]
                    contour.extend(points)
                else:
                    shape = self._aperture(aperture) if aperture is not None else None
                    if shape is None:
                        if aperture is None:
                            self._reason("a draw has no aperture selected")
                    else:
                        start = (x, y)
                        for point in points:
                            self._draw(shape, start, point, dark)
                            start = point
            elif d == 2:
                if region:
                    close_contour()
            elif d == 3:
                shape = self._aperture(aperture) if aperture is not None else None
                if shape is not None:
                    self.ops.append((_translate(shape, nx, ny), dark))
            x, y = nx, ny
        if region:
            close_contour()

    def _draw(self, shape: tuple, a: tuple[float, float], b: tuple[float, float], dark: bool) -> None:
        if shape[0] == "disc":
            self.ops.append((("stroke", a[0], a[1], b[0], b[1], shape[3]), dark))
        elif shape[0] == "poly":
            pts = [(px + a[0], py + a[1]) for px, py in shape[1]] + [(px + b[0], py + b[1]) for px, py in shape[1]]
            self.ops.append((("poly", _hull(pts)), dark))
        else:
            box = _bbox(shape)
            r = min(box[2] - box[0], box[3] - box[1]) / 2
            self._reason("a draw with a non-circular, non-polygon aperture is modelled as a round stroke of its narrow width")
            self.ops.append((("stroke", a[0], a[1], b[0], b[1], r), dark))


COPPER_EXT = re.compile(r"\.(gtl|gbl|g\d+|gp\d+|gpt|gpb)$", re.IGNORECASE)


def is_copper_gerber(path: Path) -> bool:
    name = path.name.lower()
    if name.endswith((".gpt", ".gpb")):   # Altium pad masters, not copper
        return False
    return bool(COPPER_EXT.search(name))


# ----------------------------------------------------------------------------------------------- Excellon

class Drill:
    """Excellon hits: (x, y, diameter, plated) and slots (x1, y1, x2, y2, diameter, plated), mm."""

    def __init__(self, text: str, name: str = ""):
        self.name = name
        self.hits: list[tuple[float, float, float, bool]] = []
        self.slots: list[tuple[float, float, float, float, float, bool]] = []
        self.reasons: list[str] = []
        self.plated_default = not re.search(r"non.?plated|npth", name, re.IGNORECASE)
        self._parse(text)

    def _parse(self, text: str) -> None:
        unit, zeros, integer, decimals = 25.4, "LZ", 2, 4
        fmt_seen = False
        plated = self.plated_default
        tools: dict[int, tuple[float, bool]] = {}
        tool: int | None = None
        x = y = 0.0
        header = True
        routing = down = False
        start = (0.0, 0.0)

        def num(value: str) -> float:
            if "." in value:
                return float(value) * unit
            sign = -1.0 if value.startswith("-") else 1.0
            digits = value.lstrip("+-")
            if zeros == "LZ":   # leading zeros present, trailing suppressed
                digits = digits.ljust(integer + decimals, "0")
            return sign * int(digits or "0") / 10 ** decimals * unit

        for raw in text.splitlines():
            line = raw.strip()
            if not line:
                continue
            if line.startswith(";"):
                m = re.search(r"FILE_FORMAT=(\d+):(\d+)", line)
                if m:
                    integer, decimals, fmt_seen = int(m.group(1)), int(m.group(2)), True
                if re.search(r"TYPE=NON_PLATED", line):
                    plated = False
                elif re.search(r"TYPE=PLATED", line):
                    plated = True
                continue
            if line in ("M48",):
                header = True
                continue
            if line in ("%", "M95"):
                header = False
                continue
            if line.startswith(("METRIC", "INCH")):
                unit = 1.0 if line.startswith("METRIC") else 25.4
                if "TZ" in line:
                    zeros = "TZ"
                elif "LZ" in line:
                    zeros = "LZ"
                if not fmt_seen:
                    integer, decimals = (3, 3) if unit == 1.0 else (2, 4)
                continue
            m = re.match(r"^T(\d+)(?:F\d+)?(?:S\d+)?C([\d.]+)", line)
            if m and header:
                tools[int(m.group(1))] = (float(m.group(2)) * unit, plated)
                continue
            m = re.match(r"^T(\d+)$", line)
            if m:
                tool = int(m.group(1))
                if tool and tool not in tools:
                    self.reasons.append(f"{self.name}: tool T{tool} has no size")
                continue
            if line in ("M30", "M00"):
                break
            if line == "G05":
                routing = False
                continue
            if line.startswith(("G90", "G05", "M71", "M72", "M17", "G40")):
                continue
            if line.startswith("G91"):
                self.reasons.append(f"{self.name}: incremental drill coordinates are not supported")
                continue
            if line == "M15":
                down, start = True, (x, y)
                continue
            if line == "M16":
                down = False
                continue
            coords = dict(re.findall(r"([XY])([+-]?[\d.]+)", line))
            nx = num(coords["X"]) if "X" in coords else x
            ny = num(coords["Y"]) if "Y" in coords else y
            dia, is_plated = tools.get(tool or 0, (0.0, plated))
            if "G85" in line:
                parts = line.split("G85")
                a = dict(re.findall(r"([XY])([+-]?[\d.]+)", parts[0]))
                b = dict(re.findall(r"([XY])([+-]?[\d.]+)", parts[1]))
                ax, ay = num(a["X"]) if "X" in a else x, num(a["Y"]) if "Y" in a else y
                bx, by = num(b["X"]) if "X" in b else ax, num(b["Y"]) if "Y" in b else ay
                self.slots.append((ax, ay, bx, by, dia, is_plated))
                x, y = bx, by
                continue
            if line.startswith("G00"):
                routing = True
                x, y = nx, ny
                continue
            if line.startswith(("G01", "G02", "G03")) and routing:
                if down:
                    if not line.startswith("G01"):
                        self.reasons.append(f"{self.name}: routed arcs are taken as straight slots")
                    self.slots.append((x, y, nx, ny, dia, is_plated))
                x, y = nx, ny
                continue
            if coords:
                x, y = nx, ny
                if routing and down:
                    self.slots.append((start[0], start[1], x, y, dia, is_plated))
                elif not routing:
                    self.hits.append((x, y, dia, is_plated))


# ----------------------------------------------------------------------------------------------- IPC-D-356

def parse_ipc356(text: str, copper_layers: list[str], name: str = "") -> tuple[list[dict[str, Any]], list[str]]:
    """Reference points from IPC-D-356/356A test records (317 through, 327 SMD, 367 nonplated skipped)."""
    scale = 0.0254 / 10  # CUST 0: inch, 0.0001 in
    aliases: dict[str, str] = {}
    points: list[dict[str, Any]] = []
    reasons: list[str] = []
    for raw in text.splitlines():
        line = raw.rstrip("\r\n")
        if line.startswith("P "):
            fields = line[2:].split()
            if fields[:1] == ["UNITS"]:
                spec = " ".join(fields[1:]).upper()
                if spec.startswith("CUST 0") or spec.startswith("CUST 2"):
                    scale = 0.00254
                elif spec.startswith("CUST 1") or spec.startswith("SI"):
                    scale = 0.001
                else:
                    reasons.append(f"{name}: units {spec!r} not understood")
            elif fields and re.fullmatch(r"NNAME\d+", fields[0]) and len(fields) > 1:
                aliases[fields[0]] = " ".join(fields[1:])
            continue
        if line[:3] not in ("317", "327"):
            continue
        net = line[3:17].strip()
        net = aliases.get(net, net)
        ref = line[20:26].strip()
        pin = line[27:31].strip()
        access = re.search(r"A(\d\d)", line[38:41] or "")
        xy = re.search(r"X([+-]?\d+)Y([+-]?\d+)", line[41:])
        if not xy:
            reasons.append(f"{name}: record for {ref}-{pin} has no position")
            continue
        code = int(access.group(1)) if access else 0
        if line[:3] == "317" or code == 0:
            layers = list(copper_layers)
        elif 1 <= code <= len(copper_layers):
            layers = [copper_layers[code - 1]]
        else:
            layers = [copper_layers[-1]] if copper_layers else []
            reasons.append(f"{name}: access code A{code:02d} of {ref}-{pin} is beyond the {len(copper_layers)} copper layers; taken as the bottom")
        if net in ("N/C", ""):
            net = None
        points.append({"ref": f"{ref}.{pin}" if ref else f"test@{xy.group(1)},{xy.group(2)}", "net": net,
                       "x": int(xy.group(1)) * scale, "y": int(xy.group(2)) * scale, "layers": layers, "plated_hole": line[:3] == "317"})
    return points, reasons


# ----------------------------------------------------------------------------------------------- raster + islands

class _UF:
    def __init__(self) -> None:
        self.parent: list[int] = []

    def add(self) -> int:
        self.parent.append(len(self.parent))
        return len(self.parent) - 1

    def find(self, a: int) -> int:
        parent = self.parent
        while parent[a] != a:
            parent[a] = parent[parent[a]]
            a = parent[a]
        return a

    def union(self, a: int, b: int) -> None:
        ra, rb = self.find(a), self.find(b)
        if ra != rb:
            if ra < rb:
                ra, rb = rb, ra
            self.parent[ra] = rb


_RUN = re.compile(rb"[^\x00]+")


class Copper:
    """Rasterised copper layers; runs of copper pixels labelled into islands across layers."""

    def __init__(self, layers: dict[str, list[tuple[tuple, bool]]], bbox: tuple[float, float, float, float], resolution: float):
        from PIL import Image, ImageDraw
        self.res = resolution
        self.x0, self.y0 = bbox[0] - MARGIN_MM, bbox[1] - MARGIN_MM
        self.w = max(1, math.ceil((bbox[2] - bbox[0] + 2 * MARGIN_MM) / resolution))
        self.h = max(1, math.ceil((bbox[3] - bbox[1] + 2 * MARGIN_MM) / resolution))
        self.uf = _UF()
        self.rows: dict[str, list[tuple[list[int], list[int], list[int]]]] = {}
        self.runs: list[tuple[str, int, int, int]] = []   # (layer, row, start, end) per run index
        self._image, self._draw_mod = Image, ImageDraw
        for layer, ops in layers.items():
            image = Image.new("L", (self.w, self.h), 0)
            draw = ImageDraw.Draw(image)
            for shape, dark in ops:
                self._paint(image, draw, shape, 255 if dark else 0)
            self._label(layer, image.tobytes())

    def px(self, x: float, y: float) -> tuple[float, float]:
        return (x - self.x0) / self.res, (y - self.y0) / self.res

    def _paint(self, image: Any, draw: Any, shape: tuple, fill: int) -> None:
        kind = shape[0]
        if kind == "poly":
            pts = [self.px(x, y) for x, y in shape[1]]
            if len(pts) >= 3:
                draw.polygon(pts, fill=fill)
        elif kind == "disc":
            cx, cy = self.px(shape[1], shape[2])
            r = shape[3] / self.res
            draw.ellipse([cx - r, cy - r, cx + r, cy + r], fill=fill)
        elif kind == "stroke":
            _, x1, y1, x2, y2, r = shape
            self._paint(image, draw, ("disc", x1, y1, r), fill)
            self._paint(image, draw, ("disc", x2, y2, r), fill)
            length = math.hypot(x2 - x1, y2 - y1)
            if length > 0:
                nx, ny = -(y2 - y1) / length * r, (x2 - x1) / length * r
                self._paint(image, draw, ("poly", [(x1 + nx, y1 + ny), (x2 + nx, y2 + ny), (x2 - nx, y2 - ny), (x1 - nx, y1 - ny)]), fill)
        else:  # group: own mask, then pasted with the group's polarity
            box = _bbox(shape)
            left, top = math.floor(self.px(box[0], box[1])[0]) - 1, math.floor(self.px(box[0], box[1])[1]) - 1
            right, bottom = math.ceil(self.px(box[2], box[3])[0]) + 2, math.ceil(self.px(box[2], box[3])[1]) + 2
            mask = self._image.new("L", (self.w, self.h), 0)
            mdraw = self._draw_mod.Draw(mask)
            for part, part_dark in shape[1]:
                self._paint(mask, mdraw, part, 255 if part_dark else 0)
            region = (max(0, left), max(0, top), min(self.w, right), min(self.h, bottom))
            if region[0] < region[2] and region[1] < region[3]:
                image.paste(fill, region, mask.crop(region))

    def _label(self, layer: str, data: bytes) -> None:
        w = self.w
        rows: list[tuple[list[int], list[int], list[int]]] = []
        previous: tuple[list[int], list[int], list[int]] = ([], [], [])
        for r in range(self.h):
            starts, ends, ids = [], [], []
            for m in _RUN.finditer(data, r * w, (r + 1) * w):
                s, e = m.start() - r * w, m.end() - r * w
                index = self.uf.add()
                self.runs.append((layer, r, s, e))
                starts.append(s)
                ends.append(e)
                ids.append(index)
            # 8-connectivity: runs overlap when s < pe + 1 and ps < e + 1
            ps, pe, pi = previous
            k = 0
            for a in range(len(starts)):
                while k < len(ps) and pe[k] + 1 <= starts[a]:
                    k += 1
                m = k
                while m < len(ps) and ps[m] < ends[a] + 1:
                    self.uf.union(ids[a], pi[m])
                    m += 1
            rows.append((starts, ends, ids))
            previous = (starts, ends, ids)
        self.rows[layer] = rows

    def runs_in_disc(self, layer: str, x: float, y: float, r: float) -> set[int]:
        rows = self.rows.get(layer)
        if rows is None:
            return set()
        cx, cy = self.px(x, y)
        rp = max(r / self.res, 0.5)
        found: set[int] = set()
        for row in range(max(0, math.floor(cy - rp)), min(self.h, math.ceil(cy + rp) + 1)):
            dy = row + 0.5 - cy
            if abs(dy) > rp:
                continue
            half = math.sqrt(max(0.0, rp * rp - dy * dy))
            lo, hi = cx - half, cx + half
            starts, ends, ids = rows[row]
            k = bisect.bisect_right(starts, hi) - 1
            while k >= 0 and ends[k] > lo:
                found.add(ids[k])
                k -= 1
        return found

    def runs_in_slot(self, layer: str, x1: float, y1: float, x2: float, y2: float, r: float) -> set[int]:
        steps = max(1, math.ceil(math.hypot(x2 - x1, y2 - y1) / max(self.res, r / 2)))
        found: set[int] = set()
        for i in range(steps + 1):
            found |= self.runs_in_disc(layer, x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps, r)
        return found

    def island(self, run: int) -> int:
        return self.uf.find(run)

    def nearest(self, a_roots: set[int], b_roots: set[int], reach_mm: float = 5.0, max_runs: int = 20000) -> dict[str, Any] | None:
        """Closest copper approach (pixel accurate) between two island sets on one layer, within reach_mm; None if none
        or the smaller side is too large to search."""
        sides: dict[str, tuple[list[tuple[int, int, int]], dict[int, list[tuple[int, int]]]]] = {}
        for index, (layer, row, s, e) in enumerate(self.runs):
            root = self.uf.find(index)
            if root in a_roots:
                sides.setdefault(layer, ([], {}))[0].append((row, s, e))
            elif root in b_roots:
                sides.setdefault(layer, ([], {}))[1].setdefault(row, []).append((s, e))
        reach = reach_mm / self.res
        best = None
        for layer in sorted(sides):
            a_runs, b_rows = sides[layer]
            if not a_runs or not b_rows or len(a_runs) > max_runs:
                continue
            k = math.ceil(reach)
            for row, s, e in a_runs:
                for other in range(row - k, row + k + 1):
                    for bs, be in b_rows.get(other, ()):
                        if be <= s:
                            dx, ax, bx = s - (be - 1), s, be - 1
                        elif bs >= e:
                            dx, ax, bx = bs - (e - 1), e - 1, bs
                        else:
                            dx = 0
                            ax = bx = max(s, bs)
                        d = math.hypot(dx, other - row)
                        if d <= reach and (best is None or (d, layer) < best[0]):
                            best = ((d, layer), layer, (ax, row), (bx, other))
        if best is None:
            return None
        (d, _), layer, (ax, ar), (bx, br) = best
        point = lambda c, r: [_r(self.x0 + (c + 0.5) * self.res), _r(self.y0 + (r + 0.5) * self.res)]
        return {"layer": layer, "from_mm": point(ax, ar), "to_mm": point(bx, br), "gap_mm": _r(max(0.0, d - 1) * self.res)}

    def islands(self) -> dict[int, dict[str, Any]]:
        """Island id -> {layers, bbox_mm (x1, y1, x2, y2)}."""
        out: dict[int, dict[str, Any]] = {}
        for index, (layer, row, s, e) in enumerate(self.runs):
            root = self.uf.find(index)
            entry = out.setdefault(root, {"layers": set(), "box": [s, row, e, row]})
            entry["layers"].add(layer)
            box = entry["box"]
            box[0], box[1], box[2], box[3] = min(box[0], s), min(box[1], row), max(box[2], e), max(box[3], row)
        return out


# ----------------------------------------------------------------------------------------------- copper sources

def board_copper(result: dict[str, Any]) -> tuple[dict[str, list[tuple[tuple, bool]]], list[tuple], list[str], list[str]]:
    """Copper ops per layer + plated joins from a pcb.copper.inspect result (board database)."""
    from .etch_spatial import Board, input_reasons
    board = Board(result)
    copper = [name for name in board.stack]
    reasons, warnings = input_reasons(result, copper)
    warnings = list(warnings) + [f"modelled approximately: {text}" for text in board.unmodelled[:10]]
    layers: dict[str, list[tuple[tuple, bool]]] = {name: [] for name in copper}
    for layer, items in board.items.items():
        ops = layers.setdefault(layer, [])
        for item in items:
            if item.fill:
                parts = [(("poly", [tuple(p) for p in contour.get("points_mm") or []]), not contour.get("hole"))
                         for contour in item.fill if len(contour.get("points_mm") or []) >= 3]
                parts.sort(key=lambda part: not part[1])   # outers first, then holes
                if parts:
                    ops.append((("group", parts), True))
            else:
                for x1, y1, x2, y2, half in item.strokes:
                    ops.append((("stroke", x1, y1, x2, y2, half) if (x1, y1) != (x2, y2) else ("disc", x1, y1, half), True))
    joins: list[tuple] = []
    for via in result.get("vias") or []:
        if via.get("x_mm") is not None and via.get("diameter_mm"):
            joins.append(("disc", via["x_mm"], via["y_mm"], (via.get("hole_mm") or via["diameter_mm"]) / 2, tuple(via.get("layers") or copper)))
    for pad in result.get("pads") or []:
        hole = pad.get("hole") or {}
        size = hole.get("size_mm") if isinstance(hole, dict) else None
        if size and pad.get("x_mm") is not None:
            joins.append(("disc", pad["x_mm"], pad["y_mm"], (size if isinstance(size, (int, float)) else min(size)) / 2, tuple(pad.get("layers") or copper)))
    return layers, joins, reasons, warnings


def fab_copper(directory: Path, stack: list[str], tol: float) -> tuple[dict[str, list[tuple[tuple, bool]]], list[tuple], list[str], list[str], list[dict[str, Any]]]:
    """Copper ops per board layer + plated joins from a fab package directory (Gerber + Excellon)."""
    reasons: list[str] = []
    warnings: list[str] = []
    files: list[dict[str, Any]] = []
    gerbers: list[Gerber] = []
    paths = sorted(p for p in directory.iterdir() if p.is_file())
    for path in paths:
        if not is_copper_gerber(path):
            continue
        g = Gerber(path.read_text(encoding="utf-8", errors="replace"), path.name, tol)
        g.path = path  # type: ignore[attr-defined]
        gerbers.append(g)
    if not gerbers:
        raise CamError("no copper Gerber files (.GTL/.GBL/.Gn/.GPn) in the fab package")
    layers: dict[str, list[tuple[tuple, bool]]] = {}
    inner = [name for name in stack[1:-1]]
    for g in gerbers:
        ext = g.path.suffix.lower()  # type: ignore[attr-defined]
        layer = None
        if g.physical_order and 1 <= g.physical_order <= len(stack):
            layer = stack[g.physical_order - 1]
        elif ext == ".gtl" and stack:
            layer = stack[0]
        elif ext == ".gbl" and stack:
            layer = stack[-1]
        elif re.fullmatch(r"\.g\d+", ext) and int(ext[2:]) <= len(inner):
            layer = inner[int(ext[2:]) - 1]
        if layer is None:
            reasons.append(f"{g.name}: cannot tell which board layer it is (no Layer_Physical_Order, extension {ext})")
            continue
        if layer in layers:
            reasons.append(f"{g.name}: a second file for {layer}")
            continue
        reasons.extend(g.reasons)
        warnings.extend(f"{g.name}: {note}" for note in dict.fromkeys(g.notes))
        layers[layer] = g.ops
        files.append({"name": g.name, "role": f"copper {layer}", "sha256": _sha256(g.path)})  # type: ignore[attr-defined]
    for layer in stack:
        if layer not in layers:
            reasons.append(f"no Gerber for copper layer {layer}: its copper is not seen")
    joins: list[tuple] = []
    drills = [p for p in paths if p.suffix.lower() in (".txt", ".drl", ".xln", ".exc") and _looks_excellon(p)]
    if not drills:
        reasons.append("no NC drill file in the fab package: layers are not joined through holes")
    for path in drills:
        d = Drill(path.read_text(encoding="utf-8", errors="replace"), path.name)
        reasons.extend(d.reasons)
        files.append({"name": path.name, "role": "nc-drill", "sha256": _sha256(path)})
        stem = path.stem.lower()
        if not re.search(r"(roundholes|slotholes|plated|nonplated|npth|pth|drill)$", stem) and stem != path.stem.lower().split("-")[0]:
            warnings.append(f"{path.name}: taken as through-hole drilling (all copper layers); blind/buried pairs are not separated")
        for x, y, dia, plated in d.hits:
            if plated:
                joins.append(("disc", x, y, dia / 2, tuple(stack)))
        for x1, y1, x2, y2, dia, plated in d.slots:
            if plated:
                joins.append(("slot", x1, y1, x2, y2, dia / 2, tuple(stack)))
    return layers, joins, list(dict.fromkeys(reasons)), list(dict.fromkeys(warnings)), files


def _looks_excellon(path: Path) -> bool:
    head = path.read_text(encoding="utf-8", errors="replace")[:4000]
    return "M48" in head and re.search(r"^T\d+", head, re.MULTILINE) is not None


def _sha256(path: Path) -> str:
    return "sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()


# ----------------------------------------------------------------------------------------------- reference points

def board_points(result: dict[str, Any]) -> list[dict[str, Any]]:
    from .etch_copper_at import pad_geometry
    stack = [e.get("name") for e in result.get("layer_stack") or []]
    points = []
    for pad in result.get("pads") or []:
        if pad.get("x_mm") is None:
            continue
        planes = set(pad.get("plane_layers") or [])
        layers = [layer for layer in (pad.get("layers") or []) if layer in stack and layer not in planes]
        geometry = pad_geometry(pad, layers[0]) if layers else {"offset_mm": [0.0, 0.0], "size_mm": None}
        ox, oy = _rot(*(geometry.get("offset_mm") or [0.0, 0.0]), pad.get("rotation_deg") or 0.0)
        size = geometry.get("size_mm") or [0.0, 0.0]
        points.append({"ref": f"{pad.get('designator') or '?'}.{pad.get('pin') or '?'}", "net": pad.get("net") or None,
                       "x": pad["x_mm"] + ox, "y": pad["y_mm"] + oy, "layers": layers,
                       "probe_mm": max(0.0, min(size) / 4) if size else 0.0, "plated_hole": bool(pad.get("hole"))})
    return points


def _locate(copper: Copper, point: dict[str, Any], dx: float, dy: float) -> set[int]:
    x, y = point["x"] + dx, point["y"] + dy
    found: set[int] = set()
    for layer in point["layers"]:
        runs = copper.runs_in_disc(layer, x, y, 0.0)
        if not runs and point.get("probe_mm"):
            runs = copper.runs_in_disc(layer, x, y, point["probe_mm"])
        found |= {copper.island(run) for run in runs}
    return found


# ----------------------------------------------------------------------------------------------- compare

def _r(value: float) -> float:
    return round(value, 3)


def compare(result: dict[str, Any], *, fab_dir: Path | None = None, ipc356: Path | None = None,
            resolution: float = RESOLUTION_MM, source_name: str | None = None) -> dict[str, Any]:
    from .etch_spatial import check_geometry
    check_geometry(result)
    stack = [e.get("name") for e in result.get("layer_stack") or [] if e.get("name")]
    reasons: list[str] = []
    warnings: list[str] = []
    inputs: dict[str, Any] = {"board": {"name": source_name, "native_sha256": result.get("native_sha256")}}
    if result.get("read_only_unchanged") is not True:
        reasons.append(f"the board was open with unsaved edits when read (read_only_unchanged={result.get('read_only_unchanged')!r})")
    if fab_dir is not None:
        if not fab_dir.is_dir():
            raise CamError("--fab must be a directory with the Gerber and NC drill files")
        layers, joins, r2, w2, files = fab_copper(fab_dir, stack, resolution / 2)
        inputs["fab_files"] = files
        copper_source = "fab-package"
    else:
        layers, joins, r2, w2 = board_copper(result)
        copper_source = "board-database"
    reasons += r2
    warnings += w2
    if ipc356 is not None:
        points, r3 = parse_ipc356(ipc356.read_text(encoding="utf-8", errors="replace"), stack, ipc356.name)
        reasons += r3
        inputs["ipc356"] = {"name": ipc356.name, "sha256": _sha256(ipc356)}
        reference_source = "ipc-d-356"
    else:
        points = board_points(result)
        reference_source = "board-pads"
    if not points:
        raise CamError("no reference pads (the board has no pads with positions)")
    boxes = [_bbox(shape) for ops in layers.values() for shape, dark in ops if dark]
    boxes += [(p["x"] - 1, p["y"] - 1, p["x"] + 1, p["y"] + 1) for p in points]
    bbox = (min(b[0] for b in boxes), min(b[1] for b in boxes), max(b[2] for b in boxes), max(b[3] for b in boxes))
    span = ((bbox[2] - bbox[0] + 2 * MARGIN_MM) * (bbox[3] - bbox[1] + 2 * MARGIN_MM))
    if span / (resolution * resolution) > MAX_PIXELS:
        coarse = math.sqrt(span / MAX_PIXELS)
        warnings.append(f"board area needs a coarser raster: resolution {resolution} mm -> {coarse:.4f} mm")
        resolution = coarse
    if resolution > MAX_RESOLUTION_MM:
        reasons.append(f"raster resolution {resolution:.4f} mm is coarser than {MAX_RESOLUTION_MM} mm: gaps below {2 * resolution:.3f} mm may read as shorts")
    copper = Copper(layers, bbox, resolution)
    for join in joins:
        if join[0] == "disc":
            _, x, y, r, join_layers = join
            runs = set().union(*(copper.runs_in_disc(layer, x, y, r) for layer in join_layers))
        else:
            _, x1, y1, x2, y2, r, join_layers = join
            runs = set().union(*(copper.runs_in_slot(layer, x1, y1, x2, y2, r) for layer in join_layers))
        runs_list = sorted(runs)
        for run in runs_list[1:]:
            copper.uf.union(runs_list[0], run)

    # alignment (fab only): Gerber absolute coordinates may carry the board origin
    offsets = [(0.0, 0.0)]
    origin = result.get("board_origin_nm") or {}
    if fab_dir is not None and isinstance(origin, dict) and (origin.get("x") or origin.get("y")):
        offsets.append(((origin.get("x") or 0) / 1e6, (origin.get("y") or 0) / 1e6))
    best = None
    for dx, dy in offsets:
        located = [_locate(copper, p, dx, dy) for p in points]
        hits = sum(1 for found in located if found)
        if best is None or hits > best[0]:
            best = (hits, (dx, dy), located)
    assert best is not None
    hits, offset, located = best
    if fab_dir is not None and hits < ALIGN_SHARE * len(points):
        reasons.append(f"the fab package does not line up with the board: only {hits} of {len(points)} pads land on copper "
                       "(another board revision, or an output origin that is neither absolute nor the board origin)")

    islands = copper.islands()
    island_ids = {root: i + 1 for i, root in enumerate(sorted(islands, key=lambda root: (islands[root]["box"][1], islands[root]["box"][0], root)))}

    def box_mm(root: int) -> list[float]:
        b = islands[root]["box"]
        return [_r(copper.x0 + b[0] * copper.res - offset[0]), _r(copper.y0 + b[1] * copper.res - offset[1]),
                _r(copper.x0 + b[2] * copper.res - offset[0]), _r(copper.y0 + (b[3] + 1) * copper.res - offset[1])]

    def pad_row(point: dict[str, Any]) -> dict[str, Any]:
        return {"pad": point["ref"], "x_mm": _r(point["x"]), "y_mm": _r(point["y"])}

    net_of = lambda p: p["net"] if p["net"] else f"(no net) {p['ref']}"
    by_net: dict[str, list[tuple[dict[str, Any], set[int]]]] = {}
    for point, found in zip(points, located):
        by_net.setdefault(net_of(point), []).append((point, found))
    nets_in_island: dict[int, dict[str, list[dict[str, Any]]]] = {}
    for net, rows in by_net.items():
        for point, found in rows:
            for root in found:
                nets_in_island.setdefault(root, {}).setdefault(net, []).append(point)

    opens, unconnected, net_rows = [], [], []
    for net in sorted(by_net):
        rows = by_net[net]
        groups: dict[int, list[dict[str, Any]]] = {}
        missing = []
        for point, found in rows:
            if not found:
                missing.append(point)
            for root in found:
                groups.setdefault(root, []).append(point)
        # a pad touching two islands (on two layers, no hole) joins them for this net's view only through the pad
        merged = _merge_groups(groups, rows)
        for point in missing:
            unconnected.append({"net": None if net.startswith("(no net)") else net, **pad_row(point), "layers": point["layers"]})
        status = "matched"
        if len(merged) > 1 and not net.startswith("(no net)"):
            status = "open"
            ordered = sorted(merged, key=lambda g: sorted(p["ref"] for p in g[1]))
            gap = _nearest_pads([g[1] for g in ordered])
            opens.append({"net": net, "islands": len(ordered),
                          "groups": [{"island": sorted(island_ids[r] for r in roots), "pads": sorted((pad_row(p) for p in pts), key=lambda row: row["pad"])}
                                     for roots, pts in ordered],
                          "nearest_unjoined_pads": gap, "nearest_copper": _nearest_copper(copper, ordered, offset)})
        if missing:
            status = "unconnected" if status == "matched" else status
        net_rows.append({"net": net, "pads": len(rows), "islands": len(merged), "status": status})

    shorts = []
    contact_index = _ContactIndex(result) if copper_source == "board-database" or fab_dir is not None else None
    for root, nets in nets_in_island.items():
        named = sorted(nets)
        if len(named) < 2:
            continue
        entry = {"island": island_ids[root], "nets": named, "layers": sorted(islands[root]["layers"]), "bbox_mm": box_mm(root),
                 "pads": {net: sorted((pad_row(p) for p in nets[net]), key=lambda row: row["pad"]) for net in named}}
        contacts = contact_index.contacts(named) if contact_index else []
        entry["contacts"] = contacts
        if not contacts:
            entry["contacts_note"] = "no touching copper of these nets in the board database: the short is only in this copper source"
        shorts.append(entry)
    shorts.sort(key=lambda row: (row["nets"], row["island"]))
    for row in net_rows:
        if row["status"] == "matched" and any(row["net"] in s["nets"] for s in shorts):
            row["status"] = "short"

    reached = set(nets_in_island)
    floating = [{"island": island_ids[root], "layers": sorted(islands[root]["layers"]), "bbox_mm": box_mm(root)}
                for root in islands if root not in reached]
    floating.sort(key=lambda row: row["island"])

    differences = len(opens) + len(shorts) + len(unconnected)
    status = "differences" if differences else ("indeterminate" if reasons else "match")
    counts = {"reference_pads": len(points), "nets": sum(1 for n in by_net if not n.startswith("(no net)")),
              "matched_nets": sum(1 for r in net_rows if r["status"] == "matched" and not r["net"].startswith("(no net)")),
              "opens": len(opens), "shorts": len(shorts), "unconnected_pads": len(unconnected),
              "islands": len(islands), "floating_islands": len(floating), "differences": differences}
    return {
        "schema": SCHEMA, "version": VERSION, "status": status, "copper_source": copper_source, "reference_source": reference_source,
        "resolution_mm": round(resolution, 6), "coordinate_offset_mm": [_r(offset[0]), _r(offset[1])],
        "layers": stack, "counts": counts, "opens": opens[:SHOWN], "shorts": shorts[:SHOWN], "unconnected_pads": unconnected[:SHOWN],
        "floating_islands": floating[:SHOWN], "nets": net_rows, "truncated": any(len(x) > SHOWN for x in (opens, shorts, unconnected, floating)),
        "indeterminate_reasons": list(dict.fromkeys(reasons)), "warnings": list(dict.fromkeys(warnings)), "inputs": inputs,
        "board_read_only_unchanged": result.get("read_only_unchanged"),
    }


def _merge_groups(groups: dict[int, list[dict[str, Any]]], rows: list[tuple[dict[str, Any], set[int]]]) -> list[tuple[tuple[int, ...], list[dict[str, Any]]]]:
    """Islands of one net, merged where one pad touches several (a pad on two layers is one conductor)."""
    uf = _UF()
    index = {root: uf.add() for root in sorted(groups)}
    for _point, found in rows:
        found = sorted(found)
        for root in found[1:]:
            uf.union(index[found[0]], index[root])
    merged: dict[int, tuple[list[int], list[dict[str, Any]]]] = {}
    for root in sorted(groups):
        key = uf.find(index[root])
        roots, pts = merged.setdefault(key, ([], []))
        roots.append(root)
        for p in groups[root]:
            if all(p is not q for q in pts):
                pts.append(p)
    return [(tuple(roots), pts) for roots, pts in merged.values()]


def _nearest_copper(copper: Copper, ordered: list[tuple[tuple[int, ...], list[dict[str, Any]]]], offset: tuple[float, float]) -> list[dict[str, Any]]:
    """For every group but the one with most pads: where its copper comes closest to the rest of the net (within 5 mm)."""
    largest = max(range(len(ordered)), key=lambda i: (len(ordered[i][1]), -i))
    rows = []
    for i, (roots, pts) in enumerate(ordered):
        if i == largest:
            continue
        rest = {root for j, (other, _) in enumerate(ordered) if j != i for root in other}
        hit = copper.nearest(set(roots), rest)
        if hit is not None:
            hit["from_mm"] = [_r(hit["from_mm"][0] - offset[0]), _r(hit["from_mm"][1] - offset[1])]
            hit["to_mm"] = [_r(hit["to_mm"][0] - offset[0]), _r(hit["to_mm"][1] - offset[1])]
        rows.append({"group": i + 1, "pads": sorted(p["ref"] for p in pts), "approach": hit})
    return rows


def _nearest_pads(groups: list[list[dict[str, Any]]]) -> dict[str, Any] | None:
    best = None
    for i in range(len(groups)):
        for j in range(i + 1, len(groups)):
            for a in groups[i]:
                for b in groups[j]:
                    d = math.hypot(a["x"] - b["x"], a["y"] - b["y"])
                    key = (d, a["ref"], b["ref"])
                    if best is None or key < best[0]:
                        best = (key, a, b)
    if best is None:
        return None
    _, a, b = best
    return {"from": a["ref"], "to": b["ref"], "from_mm": [_r(a["x"]), _r(a["y"])], "to_mm": [_r(b["x"]), _r(b["y"])], "distance_mm": _r(best[0][0])}


class _ContactIndex:
    """Where copper of two shorted nets touches in the board database (or meets through net-less copper)."""

    def __init__(self, result: dict[str, Any]):
        from .etch_spatial import Board
        self.board = Board(result)

    def contacts(self, nets: list[str], limit: int = 5) -> list[dict[str, Any]]:
        from .etch_spatial import item_gap, near_items
        wanted = set(nets)
        found = []
        for layer in sorted(self.board.items):
            items = [i for i in self.board.items[layer] if i.net in wanted or not i.net]
            for a in items:
                for b in near_items(self.board, layer, a.bbox):
                    if b is a or id(b) < id(a) or b.net == a.net:
                        continue
                    if b.net not in wanted and b.net:
                        continue
                    if not a.net and not b.net:
                        continue
                    gap, point = item_gap(a, b)
                    if gap <= 1e-3:
                        first, second = sorted((a, b), key=lambda item: (item.net or "", item.label()))
                        found.append({"layer": layer, "x_mm": _r(point[0]), "y_mm": _r(point[1]),
                                      "between": [f"{first.label()} ({first.net or 'no net'})", f"{second.label()} ({second.net or 'no net'})"]})
        found.sort(key=lambda row: (row["layer"], row["x_mm"], row["y_mm"], row["between"]))
        unique = []
        for row in found:
            if row not in unique:
                unique.append(row)
        return unique[:limit]


# ----------------------------------------------------------------------------------------------- CLI

def format_text(value: dict[str, Any]) -> list[str]:
    c = value["counts"]
    lines = [f"cam compare: {value['status']} ({value['copper_source']} vs {value['reference_source']}): {c['nets']} nets, "
             f"{c['reference_pads']} pads, {c['opens']} open, {c['shorts']} short, {c['unconnected_pads']} unconnected, "
             f"{c['floating_islands']} floating islands"]
    for row in value["opens"]:
        gap = row.get("nearest_unjoined_pads") or {}
        lines.append(f"  OPEN  {row['net']}: {row['islands']} islands; " + " | ".join(",".join(p["pad"] for p in g["pads"]) for g in row["groups"])
                     + (f"; nearest pads {gap['from']} ({gap['from_mm'][0]}, {gap['from_mm'][1]}) - {gap['to']} ({gap['to_mm'][0]}, {gap['to_mm'][1]}) mm" if gap else ""))
        for near in row.get("nearest_copper") or []:
            hit = near["approach"]
            if hit:
                lines.append(f"        gap {hit['gap_mm']} mm on {hit['layer']}: ({hit['from_mm'][0]}, {hit['from_mm'][1]}) [{','.join(near['pads'])}] - ({hit['to_mm'][0]}, {hit['to_mm'][1]})")
    for row in value["shorts"]:
        where = "; ".join(f"{c['layer']} ({c['x_mm']}, {c['y_mm']}) {' / '.join(c['between'])}" for c in row["contacts"]) or row.get("contacts_note", "")
        lines.append(f"  SHORT {' + '.join(row['nets'])}: {where}")
    for row in value["unconnected_pads"]:
        lines.append(f"  NO COPPER {row['pad']} ({row['net']}) at ({row['x_mm']}, {row['y_mm']})")
    for reason in value["indeterminate_reasons"]:
        lines.append(f"  indeterminate: {reason}")
    for warning in value["warnings"][:10]:
        lines.append(f"  warning: {warning}")
    return lines


def run(args: Any, bridge_factory: Callable[[], Any] | None) -> int:
    import sys
    from .etch_spatial import load_geometry
    result, provenance = load_geometry(args.source, bridge_factory=bridge_factory, no_cache=getattr(args, "no_cache", False),
                                       log=lambda m: print(m, file=sys.stderr))
    name = re.split(r"[\\/]", str(args.source))[-1]
    value = compare(result, fab_dir=Path(args.fab).expanduser() if args.fab else None,
                    ipc356=Path(args.ipc356).expanduser() if args.ipc356 else None,
                    resolution=args.resolution_nm / 1_000_000 if args.resolution_nm else RESOLUTION_MM, source_name=name)
    value["inputs"]["board"]["geometry"] = provenance.get("source")
    if args.json:
        print(json.dumps(value, indent=2))
    else:
        print("\n".join(format_text(value)))
    if value["status"] == "differences":
        return EXIT_DIFFERENCES
    return EXIT_INDETERMINATE if value["status"] == "indeterminate" else EXIT_MATCH
