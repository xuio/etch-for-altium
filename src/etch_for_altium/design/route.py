"""Typed route source (ROUTE-DSL1A, H167/H169/H197): hand-drawn copper written as Python, compiled to copper IR.

A route is drawn by the LLM in the loop (H167: no auto-router); this module only removes the coordinate
bookkeeping. A path starts at an anchor (``pad("U1.12")``, ``pad("S1.2#1")``, ``mark("NET.name")``, ``at(x, y)``,
each with ``.off(dx, dy)``) and continues with legs:

- ``.to(anchor)``      to an anchor; the corner style inserts the bend (45 deg straight-first by default)
- ``.go(dir, length)`` a leg in a direction word (E, NE, N, ... SE) or an angle in degrees (counter-clockwise)
- ``.x(v)`` / ``.y(v)`` run horizontally / vertically to a coordinate (a length or an anchor's x / y)
- ``.at(x, y)``        escape hatch: a straight leg to exact board coordinates, no bend inserted
- ``.via(style)``      a via of the named style at the current point; the path continues on the other layer
- ``.mark(name)``      names the current point for branches (``mark("NET.name")``, which start on the mark's
                       layer); the corner there stays sharp

Every length carries a unit (H169): ``"0.5mm"``, ``"20mil"`` or a ``Length``; bare numbers and floats are refused.
Corners default to 45 degrees with arc corners of the profile radius (H197: 0.4 mm), shrunk where legs are short;
the corner geometry is etch_routing_paths' (``legs``, ``expand_corners``, ``segments``). ``compile_routes``
resolves anchors against a ``Placement`` (pad centres, e.g. from a pcb.routing.context reply), so a moved part
moves every route anchored to it, and emits ``{"resources": [copper IR net resources]}`` for copper plan/apply
and ``etch copper check``. Widths come from the width rule rows (net row, preferred) or the route default."""
from __future__ import annotations

import copy
import hashlib
import json
import math
import re
from typing import Any, Iterable

from ..copper_ir import drop_contained, net_resource, summary
from ..etch_lengths import Length, LengthError, parse_length
from ..etch_routing_paths import ARC_STYLES, DIRECTIONS, legs, segments
from .core import DesignError
from .header import NetClass

TOP, BOTTOM = "Top Layer", "Bottom Layer"
STYLES = ("45", "45-arc", "90", "90-arc", "any")
MODES = ("walkaround", "shove")  # resolver mode per path / net (ROUTE-DSL1D-A, owner H200)
PUSH_LIMIT_NM = 1_000_000  # the farthest a shove moves a push=True via (ROUTE-DSL1D-A)
# shove limits (ROUTE-DSL1D-B, owner H200 c): over any of them the head falls back to walkaround and says why
SHOVE_LIMITS = {"max_routes": 4, "max_displacement": 5_000_000, "max_depth": 1}
MAX_DEPTH = 8  # the deepest shove chain shove_limits may ask for (ROUTE-DSL1D-C)
# springback (ROUTE-DSL1D-C): a displaced leg keeps its original points and re-solves only the span the head blocks,
# padded by SPRING_PAD_NM on each side, sampled every SPRING_PIECE_NM
SPRING_PIECE_NM, SPRING_PAD_NM = 250_000, 1_000_000
# a pair member counts as coupled to the other where it lies within PAIR_TOL_NM of the other offset by the gap
PAIR_TOL_NM = 10_000
# solve_leg's own blocker text inside a pair refusal ("; blocked by X (the straight leg hits Y)"), BATCH-FIX8
_PAIR_OWN_BLOCKER = re.compile(r"; blocked by [^;]*")
NM = 1_000_000
DEFAULT_MIN_FEATURE_NM = 100_000  # COMPILE-FILLET1/2: smallest arc radius / corner leg piece a fillet may leave


def length(value: Any, what: str = "length") -> int:
    """A signed length in nm; ``"-1mm"`` is allowed for offsets. Bare numbers raise BARE_LENGTH / FLOAT_QUANTITY."""
    neg = isinstance(value, str) and value.strip().startswith("-")
    try:
        nm = parse_length(value.strip()[1:] if neg else value, what)
    except LengthError as e:
        raise DesignError(e.code, str(e), where=what) from None
    return -nm if neg else nm


class Anchor:
    """A point resolved at compile time; ``off`` adds a unit-carrying offset."""

    def __init__(self, dx: int = 0, dy: int = 0):
        self.dx, self.dy = dx, dy

    def off(self, dx: Any, dy: Any) -> "Anchor":
        out = self._copy()
        out.dx, out.dy = self.dx + length(dx, "off dx"), self.dy + length(dy, "off dy")
        return out

    def _copy(self) -> "Anchor":
        out = object.__new__(type(self)); out.__dict__.update(self.__dict__); return out

    def resolve(self, ctx: "_Ctx") -> tuple[int, int]:
        x, y = self._base(ctx)
        return x + self.dx, y + self.dy

    def _base(self, ctx: "_Ctx") -> tuple[int, int]:
        raise NotImplementedError


class pad(Anchor):
    """Centre of pad ``REF.PAD`` (``#i`` picks the i-th pad of that name, in placement order)."""

    def __init__(self, name: str):
        super().__init__()
        if not isinstance(name, str) or "." not in name:
            raise DesignError("ROUTE_ANCHOR_SYNTAX", f"pad({name!r}): give 'REF.PAD' such as 'U1.12'")
        self.name = name

    def _base(self, ctx):
        return ctx.placement.pad(self.name)

    def __repr__(self):
        return f"pad({self.name!r})"


class at(Anchor):
    """Absolute board coordinates (each with a unit)."""

    def __init__(self, x: Any, y: Any):
        super().__init__()
        self.x, self.y = length(x, "at x"), length(y, "at y")

    def _base(self, ctx):
        return self.x, self.y


class mark(Anchor):
    """A point named by ``.mark(name)`` on an earlier path: ``mark("NET.name")``."""

    def __init__(self, name: str):
        super().__init__()
        self.name = name

    def _base(self, ctx):
        if self.name not in ctx.marks:
            raise DesignError("ROUTE_MARK_UNKNOWN", f"mark({self.name!r}) is not set by an earlier path")
        return ctx.marks[self.name][0]


class Placement:
    """Pad centres in nm by ``REF.PAD`` (a list: several pads may share a name). Machine data, not source."""

    def __init__(self, pads: dict[str, list[tuple[int, int]]]):
        self.pads = {k: [(int(x), int(y)) for x, y in v] for k, v in pads.items()}

    @classmethod
    def from_context(cls, ctx: dict[str, Any]) -> "Placement":
        block = ctx.get("pads") or {}
        cols = block.get("columns") or []
        ix, iy, ip = cols.index("x"), cols.index("y"), cols.index("pad")
        scale = {"mm": NM, "mil": 25_400, "um": 1_000}.get(ctx.get("units", "mm"), NM)
        out: dict[str, list[tuple[int, int]]] = {}
        for row in block.get("rows") or []:
            p = (round(row[ix] * scale), round(row[iy] * scale))
            if p not in out.setdefault(row[ip], []):
                out[row[ip]].append(p)
        # Pads of nets outside the context's net scope are obstacle rows (kind pad, l/b/r/t box, ref): box centre.
        obs = ctx.get("obstacles") or {}
        oc = obs.get("columns") or []
        for row in obs.get("rows") or []:
            r = dict(zip(oc, row))
            if r.get("kind") == "pad" and r.get("ref"):
                p = (round((r["l"] + r["r"]) / 2 * scale), round((r["b"] + r["t"]) / 2 * scale))
                if p not in out.setdefault(r["ref"], []):
                    out[r["ref"]].append(p)
        return cls(out)

    def moved(self, ref: str, dx: Any, dy: Any) -> "Placement":
        ox, oy = length(dx, "moved dx"), length(dy, "moved dy")
        return Placement({k: [(x + ox, y + oy) for x, y in v] if k.split(".")[0] == ref else v
                          for k, v in self.pads.items()})

    def pad(self, name: str) -> tuple[int, int]:
        """Centre of pad ``name`` ("U1.1" or "X1.4#i"). ``#i`` is 0-based in ctx row order: pads rows first, then
        obstacle rows; copper_check/copper_digest name copies 1-based. A bare name of a designator pin with more than
        one pad is refused (ROUTE_ANCHOR_AMBIGUOUS, candidates listed in mm) instead of silently taking #0."""
        key, hashed, idx = name.partition("#")
        rows = self.pads.get(key) or []
        if hashed:
            if not (idx.isascii() and idx.isdigit()):
                raise DesignError("ROUTE_ANCHOR_SYNTAX", f"pad {name!r}: the copy index after '#' must be a 0-based integer",
                                  pad=name)
            i = int(idx)
        elif len(rows) > 1:
            candidates = ", ".join(f"{key}#{n} ({x / 1_000_000:g}, {y / 1_000_000:g})" for n, (x, y) in enumerate(rows))
            raise DesignError("ROUTE_ANCHOR_AMBIGUOUS", f"pad {name!r} names {len(rows)} pads; give one of {candidates}",
                              pad=name)
        else:
            i = 0
        if i >= len(rows):
            raise DesignError("ROUTE_ANCHOR_UNKNOWN", f"pad {name!r} is not in the placement", pad=name)
        return rows[i]


class ViaStyle:
    def __init__(self, diameter: Any, hole: Any, *, tent: bool = False, span: tuple[str, str] = (TOP, BOTTOM)):
        self.diameter, self.hole = length(diameter, "via diameter"), length(hole, "via hole")
        self.tent, self.span = bool(tent), span


class Path:
    def __init__(self, routes: "Routes", net: str, start: Anchor, layer: str, style: str | None,
                 mode: str | None = None, fixed: bool = False):
        self.routes, self.net, self.start, self.layer, self.style = routes, net, start, layer, style
        self.mode, self.fixed = _mode(mode, allow_none=True), bool(fixed)
        self.ops: list[tuple[Any, ...]] = []

    def to(self, anchor: Anchor, bend: str | None = None) -> "Path":
        if not isinstance(anchor, Anchor):
            raise DesignError("ROUTE_ANCHOR_SYNTAX", f"to({anchor!r}): give pad(), mark() or at()")
        self.ops.append(("to", anchor, bend)); return self

    def go(self, direction: str | int, dist: Any) -> "Path":
        if isinstance(direction, str):
            if direction.upper() not in DIRECTIONS:
                raise DesignError("ROUTE_DIRECTION", f"go({direction!r}): use one of {sorted(DIRECTIONS)} or degrees")
            angle = DIRECTIONS[direction.upper()]
        elif isinstance(direction, int) and not isinstance(direction, bool):
            angle = direction
        else:
            raise DesignError("ROUTE_DIRECTION", f"go({direction!r}): a direction word or integer degrees")
        self.ops.append(("go", angle, length(dist, f"{self.net} go"))); return self

    def x(self, value: Any) -> "Path":
        self.ops.append(("x", value if isinstance(value, Anchor) else length(value, f"{self.net} x"))); return self

    def y(self, value: Any) -> "Path":
        self.ops.append(("y", value if isinstance(value, Anchor) else length(value, f"{self.net} y"))); return self

    def at(self, x: Any, y: Any) -> "Path":
        self.ops.append(("at", at(x, y))); return self

    def via(self, style: str = "default", layer: str | None = None, push: bool = False) -> "Path":
        """``push=True`` (between two ``auto`` legs only) makes the spot a hint a shove head may move the via off."""
        if style not in self.routes.vias:
            raise DesignError("VIA_STYLE_UNKNOWN", f"via({style!r}): declare it in Routes(vias={{...}})")
        self.ops.append(("via", style, layer, bool(push))); return self

    def mark(self, name: str) -> "Path":
        self.ops.append(("mark", f"{self.net}.{name}")); return self

    def auto(self, anchor: Anchor, *, through: Iterable[Anchor] = ()) -> "Path":
        """Solve the legs to ``anchor`` with the walkaround resolver (H198), through pinned waypoints in order. It
        stays on the current layer and adds no vias; ``compile_routes`` needs ``context=``."""
        pins = [*through, anchor]
        for a in pins:
            if not isinstance(a, Anchor):
                raise DesignError("ROUTE_ANCHOR_SYNTAX", f"auto({a!r}): give pad(), mark() or at()")
        self.ops.append(("auto", tuple(pins))); return self


class Routes:
    """Route source: defaults (width, corner style, arc radius, via styles) and paths in drawing order."""

    def __init__(self, *, width: Any, style: str = "45-arc", arc_radius: Any = "0.4mm",
                 vias: dict[str, ViaStyle] | None = None, bend: str | None = None, mode: str = "walkaround",
                 modes: dict[Any, str] | None = None, shove_limits: dict[str, Any] | None = None,
                 pairs: Iterable[Any] = ()):
        """``mode`` is the resolver mode of every path, ``modes`` per net name or per ``NetClass`` (the header's
        class object: every net of the class; a net key wins over a class key, ROUTE-DSL1D-B); ``path(mode=...)``
        wins over both. ``"shove"`` is opt-in (ROUTE-DSL1D-A). ``shove_limits`` overrides ``SHOVE_LIMITS``:
        ``max_routes`` (routes one head may displace), ``max_displacement`` (farthest a displaced route or via
        moves), ``max_depth`` (1..8: how many waves of routes behind a displaced route may move, ROUTE-DSL1D-C).
        ``pairs`` (header ``DiffPair`` objects or 2-tuples of net names) are shoved as one unit: both members move
        together and keep their gap (each member auto legs joined by vias, the same leg count; shoved leg by leg,
        the vias stay, SHOVE-PAIR-ML1)."""
        self.mode = _mode(mode)
        self.modes = _modes(modes)
        self.shove_limits = _shove_limits(shove_limits)
        self.pairs = _pairs(pairs)
        if style not in STYLES:
            raise DesignError("ROUTE_STYLE", f"style {style!r}: one of {STYLES}")
        self.width, self.style, self.bend = length(width, "width"), style, bend
        self.arc_radius = length(arc_radius, "arc_radius")
        self.vias = dict(vias or {})
        self.paths: list[Path] = []

    def path(self, net: str, start: Anchor, layer: str | None = None, style: str | None = None,
             mode: str | None = None, fixed: bool = False) -> Path:
        """A new path of ``net``; layer defaults to the start mark's layer, else Top. ``fixed=True``: a shove never
        moves it."""
        if style is not None and style not in STYLES:
            raise DesignError("ROUTE_STYLE", f"style {style!r}: one of {STYLES}")
        p = Path(self, net, start, layer, style, mode, fixed)
        self.paths.append(p)
        return p


def _mode(mode: Any, allow_none: bool = False) -> str | None:
    if mode is None and allow_none:
        return None
    if mode not in MODES:
        raise DesignError("ROUTE_MODE", f"mode {mode!r}: one of {MODES}")
    return mode


def _modes(modes: dict[Any, str] | None) -> dict[str, str]:
    nets: dict[str, str] = {}
    by_class: dict[str, tuple[str, str]] = {}
    for key, value in (modes or {}).items():
        value = _mode(value)
        if isinstance(key, NetClass):
            for net in key.nets:
                if net in by_class and by_class[net][1] != value:
                    raise DesignError("ROUTE_MODE", f"net {net}: class {by_class[net][0]} says {by_class[net][1]!r}, "
                                      f"class {key.name} says {value!r}; give the net its own key")
                by_class[net] = (key.name, value)
        elif isinstance(key, str) and key:
            nets[key] = value
        else:
            raise DesignError("ROUTE_MODE", f"modes key {key!r}: a net name or a NetClass")
    return {**{net: v for net, (_, v) in by_class.items()}, **nets}


def _shove_limits(given: dict[str, Any] | None) -> dict[str, int]:
    out = dict(SHOVE_LIMITS)
    for key, value in (given or {}).items():
        if key == "max_routes" and isinstance(value, int) and not isinstance(value, bool) and value >= 0:
            out[key] = value
        elif key == "max_displacement":
            out[key] = length(value, "max_displacement")
        elif key == "max_depth" and isinstance(value, int) and not isinstance(value, bool) and 1 <= value <= MAX_DEPTH:
            out[key] = value
        else:
            raise DesignError("ROUTE_SHOVE_LIMIT", f"shove_limits {key}={value!r}: max_routes (int >= 0), "
                              f"max_displacement (a length) or max_depth (int 1..{MAX_DEPTH})")
    return out


def _plen(pts: list[tuple[int, int]]) -> float:
    return sum(math.dist(a, b) for a, b in zip(pts, pts[1:]))


def _pairs(given: Iterable[Any]) -> dict[str, tuple[str, str]]:
    """``{net: (pair name, partner net)}`` of ``Routes(pairs=...)`` (ROUTE-DSL1D-C)."""
    out: dict[str, tuple[str, str]] = {}
    for e in given or ():
        a = b = name = None
        if hasattr(e, "positive") and hasattr(e, "negative"):
            name, a, b = getattr(e, "name", None), e.positive, e.negative
        elif isinstance(e, (tuple, list)) and len(e) == 2:
            a, b = e
            name = f"{a}/{b}"
        if not (isinstance(a, str) and isinstance(b, str) and a and b and a != b) or a in out or b in out:
            raise DesignError("ROUTE_SHOVE_PAIR", f"pairs entry {e!r}: a DiffPair or a 2-tuple of two different net "
                              "names, each net in one pair")
        out[a], out[b] = (name, b), (name, a)
    return out


def _offset(pts: list[tuple[int, int]], d: float) -> list[tuple[int, int]]:
    """``pts`` offset by ``d`` to the left of its direction (miter joins); one point per input point."""
    segs = [(a, b) for a, b in zip(pts, pts[1:]) if a != b]
    if not segs or len(segs) != len(pts) - 1:
        raise DesignError("ROUTE_UNSOLVABLE", "pair shove: repeated points in a pair member")
    nrm = []
    for a, b in segs:
        L = math.dist(a, b)
        nrm.append((-(b[1] - a[1]) / L, (b[0] - a[0]) / L))
    out = [(segs[0][0][0] + d * nrm[0][0], segs[0][0][1] + d * nrm[0][1])]
    for k in range(1, len(segs)):
        n1, n2 = nrm[k - 1], nrm[k]
        mx, my = n1[0] + n2[0], n1[1] + n2[1]
        c = (mx * n1[0] + my * n1[1])
        if abs(c) < 1e-9:
            raise DesignError("ROUTE_UNSOLVABLE", "pair shove: the pair turns back on itself")
        out.append((segs[k][0][0] + d * mx / c, segs[k][0][1] + d * my / c))
    out.append((segs[-1][1][0] + d * nrm[-1][0], segs[-1][1][1] + d * nrm[-1][1]))
    return [(round(x), round(y)) for x, y in out]


def _near(pts: list[tuple[int, int]], q: tuple[int, int]) -> tuple[float, int, tuple[int, int]]:
    """(distance, segment index, foot point) of ``q`` on the polyline ``pts``."""
    best: tuple[float, int, tuple[int, int]] = (math.inf, 0, tuple(pts[0]))
    for i, (a, b) in enumerate(zip(pts, pts[1:])):
        dx, dy = b[0] - a[0], b[1] - a[1]
        L2 = dx * dx + dy * dy
        t = 0.0 if not L2 else max(0.0, min(1.0, ((q[0] - a[0]) * dx + (q[1] - a[1]) * dy) / L2))
        f = (round(a[0] + t * dx), round(a[1] + t * dy))
        if math.dist(q, f) < best[0]:
            best = (math.dist(q, f), i, f)
    return best


class _PairField:
    """The resolver's view of a pair centreline (ROUTE-DSL1D-C): a centreline segment is free when both member
    segments, offset by ``-half`` (net ``a``) and ``+half`` (net ``b``) to its left, keep clearance with width
    ``width``. A point (zero-length segment) uses ``normal``. The pair's own vias (``vias``, field items killed with
    the members but staying where the author put them) are obstacles for both members except on a segment at a span
    end (SHOVE-PAIR-ML3), so the centreline cannot turn back behind them: ``walls`` (rays from the leg-end vias
    away from the span) are crossed by neither member."""

    def __init__(self, field: Any, a: str, b: str, half: float, width: int, normal: tuple[float, float],
                 vias: Iterable[dict[str, Any]] = (), walls: Iterable[dict[str, Any]] = ()):
        self.field, self.a, self.b, self.half, self.width, self.normal = field, a, b, half, width, normal
        self.vias, self.walls = list(vias), list(walls)
        self.normals: dict[tuple[int, int], tuple[float, float]] = {}  # per end point (the span's own direction)
        self.bounds = None  # the member checks below include the outline

    def _via(self, p: tuple[int, int], q: tuple[int, int], net: str, own: bool) -> str | None:
        from .. import copper_check
        from .resolve import SAFETY_NM
        for v in self.vias + (self.walls if own else []):
            if (own or v["net"] != net) and (copper_check._core_dist(("seg", p, q), v["core"])[0] - v["r"] - self.width / 2
                                    < self.field.gap(net, v["net"]) + SAFETY_NM):
                return v["label"]
        return None

    def blocker(self, p: tuple[int, int], q: tuple[int, int], net: str, layer: str, halfw: float,
                skip: Any = None) -> str | None:
        L = math.dist(p, q)
        n = ((p[1] - q[1]) / L, (q[0] - p[0]) / L) if L else self.normals.get(tuple(p), self.normal)
        own = tuple(p) not in self.normals and tuple(q) not in self.normals  # a span end may meet its own via
        for net_, d in ((self.a, -self.half), (self.b, self.half)):
            o = (n[0] * d, n[1] * d)
            pp, qq = (round(p[0] + o[0]), round(p[1] + o[1])), (round(q[0] + o[0]), round(q[1] + o[1]))
            lab = self.field.blocker(pp, qq, net_, layer, self.width / 2, skip) or self._via(pp, qq, net_, own)
            if lab:
                return lab
        return None


class _DrcFail(Exception):
    """The offline DRC subset found violations in a shove's result (ROUTE-DSL1D-C)."""


def _pieces(pts: list[tuple[int, int]], piece: int) -> list[tuple[int, int]]:
    out = [tuple(pts[0])]
    for a, b in zip(pts, pts[1:]):
        dx, dy = b[0] - a[0], b[1] - a[1]
        k = max(1, int(max(abs(dx), abs(dy)) // piece))
        out += [(a[0] + round(dx * i / k), a[1] + round(dy * i / k)) for i in range(1, k)] + [tuple(b)]
    return out


def _simplify(pts: list[tuple[int, int]]) -> list[tuple[int, int]]:
    """Drop repeated points and points on the line of their neighbours (within 2 nm)."""
    out: list[tuple[int, int]] = []
    for q in pts:
        q = tuple(q)
        if out and out[-1] == q:
            continue
        if len(out) >= 2:
            (ax, ay), (bx, by) = out[-2], out[-1]
            cross = (bx - ax) * (q[1] - ay) - (by - ay) * (q[0] - ax)
            dot = (bx - ax) * (q[0] - bx) + (by - ay) * (q[1] - by)
            if dot >= 0 and abs(cross) <= 2 * math.dist((ax, ay), q):
                out[-1] = q
                continue
        out.append(q)
    return out


def _spring_cut(field: Any, orig: list[tuple[int, int]], *, net: str, layer: str, width: int,
                skip: Any = None) -> tuple[list[tuple[int, int]], tuple[int, int] | None] | None:
    """Springback span of ``orig`` (ROUTE-DSL1D-C): (pieces, None) when the field allows all of it, (pieces, (i0, i1))
    for the blocked pieces padded by SPRING_PAD_NM, None when the whole leg is blocked (re-solve it end to end)."""
    pts = _pieces(orig, SPRING_PIECE_NM)
    bad = [i for i in range(len(pts) - 1) if field.blocker(pts[i], pts[i + 1], net, layer, width / 2, skip)]
    if not bad:
        return pts, None
    k = max(1, SPRING_PAD_NM // SPRING_PIECE_NM)
    i0, i1 = max(0, bad[0] - k), min(len(pts) - 1, bad[-1] + 1 + k)
    if i0 == 0 and i1 == len(pts) - 1:
        return None
    return pts, (i0, i1)


def _spring(orig: list[tuple[int, int]], cut: tuple[list[tuple[int, int]], tuple[int, int] | None],
            solve: Any) -> list[tuple[int, int]]:
    """Springback: ``orig`` where the field allows, a re-solve (``solve(a, b)``) only over the blocked span."""
    pts, span = cut
    if span is None:
        return [tuple(p) for p in orig]
    i0, i1 = span
    return _simplify(pts[:i0] + [tuple(q) for q in solve(pts[i0], pts[i1])] + pts[i1 + 1:])


class _OverLimit(Exception):
    def __init__(self, name: str, value: int, limit: int, what: str):
        super().__init__(f"over limit {name}: {what}")
        self.info = {"name": name, "value": value, "max": limit}


def _seg_dist(p: tuple[float, float], a: Iterable[float], b: Iterable[float]) -> float:
    (ax, ay), (bx, by) = a, b
    dx, dy = bx - ax, by - ay
    t = 0.0 if dx == dy == 0 else max(0.0, min(1.0, ((p[0] - ax) * dx + (p[1] - ay) * dy) / (dx * dx + dy * dy)))
    return math.dist(p, (ax + t * dx, ay + t * dy))


def _outline(members: Iterable[dict[str, Any]]) -> tuple[list[tuple[float, float]], list[tuple[Any, Any]]]:
    """Points (track ends, arc ends + mid, vias) and segments (tracks, arc chords) of a member list."""
    pts, segs = [], []
    for m in members:
        if m["kind"] == "track":
            pts += [tuple(m["start_nm"]), tuple(m["end_nm"])]; segs.append((m["start_nm"], m["end_nm"]))
        elif m["kind"] == "arc":
            a0, a1 = m["start_angle_udeg"] / 1e6, m["end_angle_udeg"] / 1e6
            a1 += 360 if a1 <= a0 else 0
            ends = [(m["center_nm"][0] + m["radius_nm"] * math.cos(math.radians(a)),
                     m["center_nm"][1] + m["radius_nm"] * math.sin(math.radians(a))) for a in (a0, (a0 + a1) / 2, a1)]
            pts += ends; segs += [(ends[0], ends[1]), (ends[1], ends[2])]
        elif m["kind"] == "via":
            pts.append(tuple(m["at_nm"])); segs.append((m["at_nm"], m["at_nm"]))
    return pts, segs


def _displacement(before: list[dict[str, Any]], after: list[dict[str, Any]]) -> int:
    """How far a displaced route moved: the largest distance of a point of ``after`` from the ``before`` copper."""
    _, segs = _outline(before)
    pts, _ = _outline(after)
    if not segs:
        return 0
    return round(max((min(_seg_dist(p, a, b) for a, b in segs) for p in pts), default=0.0))


class _Ctx:
    def __init__(self, placement: Placement):
        self.placement, self.marks = placement, {}


def _widths(rules: dict[str, Any] | None) -> dict[str, int]:
    block = (rules or {}).get("width") or {}
    cols = block.get("columns") or []
    out = {}
    for row in block.get("rows") or []:
        r = dict(zip(cols, row))
        if r.get("layer", "*") == "*" and isinstance(r.get("preferred"), (int, float)):
            out[r["net"]] = round(r["preferred"] * NM)
    return out


def _width_bounds(rules: dict[str, Any] | None) -> dict[str, tuple[Any, Any]]:
    """``{net: (min_nm | None, max_nm | None)}`` of the all-layer width rule rows (the offline DRC subset)."""
    block = (rules or {}).get("width") or {}
    cols = block.get("columns") or []
    out = {}
    for row in block.get("rows") or []:
        r = dict(zip(cols, row))
        if r.get("layer", "*") == "*":
            out[r["net"]] = tuple(round(r[k] * NM) if isinstance(r.get(k), (int, float)) else None
                                  for k in ("min", "max"))
    return out


def _plain_corners(plain: dict[tuple[Any, ...], dict[str, Any]],
                   resources: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """The plain corners (COMPILE-FILLET1) that are in the returned copper: a track end of the same net and layer within
    50 nm (the IR grid snaps ends), reported at that end; corners of refused or replaced runs drop out."""
    ends: dict[tuple[str, str], list[list[int]]] = {}
    for res in resources:
        for m in res["members"]:
            if m["kind"] == "track":
                ends.setdefault((res["net"], m["layer"]), []).extend([m["start_nm"], m["end_nm"]])
    out = []
    for c in plain.values():
        hit = [e for e in ends.get((c["net"], c["layer"]), [])
               if abs(e[0] - c["at_nm"][0]) <= 50 and abs(e[1] - c["at_nm"][1]) <= 50]
        if hit:
            out.append({**c, "at_nm": list(hit[0])})
    return sorted(out, key=lambda c: (c["net"], c["layer"], c["at_nm"]))


def _flush(run: list[tuple[int, int]], layer: str, width: int, style: str, radius: int, where: str,
           notes: list[str], verify: Any = None, *, mf: int | None = None,
           plain: dict[tuple[Any, ...], dict[str, Any]] | None = None) -> list[dict[str, Any]]:
    """``verify(members) -> obstacle label | None`` (solved runs): arc corners that would cut a clearance fall back to
    sharp 45-degree corners for this run, with a note. ``mf`` (nm): an arc corner whose radius or leftover leg piece
    would be below it is a plain corner (COMPILE-FILLET1), recorded in ``plain`` by (where, layer, at_nm)."""
    if verify is not None and style in ARC_STYLES:
        loc: dict[tuple[Any, ...], dict[str, Any]] = {}
        out = _flush(run, layer, width, style, radius, where, notes, mf=mf, plain=loc)
        lab = verify(out)
        if lab is None:
            if plain is not None:
                plain.update(loc)
            return out
        notes.append(f"{where}: arc corners would cut the clearance to {lab}; this run keeps sharp corners")
        style = "45"
    pts = [run[0]]
    for p in run[1:]:
        if p != pts[-1]:
            pts.append(p)
    if len(pts) < 2:
        return []
    mm = [(x / NM, y / NM) for x, y in pts]
    flat: list[dict[str, Any]] = []
    pieces = segments(mm, arc_radius=radius / NM if style in ARC_STYLES else None, notes=notes, where=where,
                      min_feature=mf / NM if mf else None, plain=flat)
    for c in flat:
        at = [round(c["at"][0] * NM), round(c["at"][1] * NM)]
        if plain is not None:
            plain[(where, layer, *at)] = {"net": where.split(" path ")[0], "layer": layer, "at_nm": at,
                                          "radius_nm": round(c["radius"] * NM), "reason": c["reason"],
                                          "min_feature_nm": mf}
    out = []
    for pc in pieces:
        if pc["kind"] == "track":
            out.append({"kind": "track", "layer": layer, "width_nm": width,
                        "start_nm": [round(pc["a"][0] * NM), round(pc["a"][1] * NM)],
                        "end_nm": [round(pc["b"][0] * NM), round(pc["b"][1] * NM)]})
        else:
            out.append({"kind": "arc", "layer": layer, "width_nm": width,
                        "center_nm": [round(pc["c"][0] * NM), round(pc["c"][1] * NM)], "radius_nm": round(pc["r"] * NM),
                        "start_angle_udeg": round(pc["start"] * 1e6), "end_angle_udeg": round(pc["end"] * 1e6) or 360_000_000})
    return out


def _bend(a: tuple[int, int], b: tuple[int, int], style: str, bend: str | None) -> list[tuple[int, int]]:
    mids = legs((a[0] / NM, a[1] / NM), (b[0] / NM, b[1] / NM), style, bend)
    return [(round(x * NM), round(y * NM)) for x, y in mids]


def _declared_vias(routes: Routes, ctx: _Ctx) -> list[dict[str, Any]]:
    """Every via the source declares, as resolver obstacles, before any leg is solved (ROUTE-DSL1B2).

    Via positions never depend on the solver (an ``auto`` leg ends at its anchor), so an early auto leg must not
    run over the via a later path puts down. Paths whose anchors cannot be resolved yet are skipped here; the main
    pass reports them."""
    saved, out = dict(ctx.marks), []
    for n, p in enumerate(routes.paths):
        try:
            cur = p.start.resolve(ctx)
            for i, op in enumerate(p.ops):
                kind = op[0]
                if kind in ("to", "at"):
                    cur = op[1].resolve(ctx)
                elif kind == "go":
                    a = math.radians(op[1])
                    cur = (cur[0] + round(op[2] * math.cos(a)), cur[1] + round(op[2] * math.sin(a)))
                elif kind in ("x", "y"):
                    v = op[1].resolve(ctx)[0 if kind == "x" else 1] if isinstance(op[1], Anchor) else op[1]
                    cur = (v, cur[1]) if kind == "x" else (cur[0], v)
                elif kind == "auto":
                    cur = op[1][-1].resolve(ctx)
                elif kind == "mark":
                    ctx.marks[op[1]] = (cur, None)
                elif kind == "via":
                    out.append({"net": p.net, "layer": "Multi-Layer", "core": ("seg", cur, cur),
                                "r": routes.vias[op[1]].diameter / 2, "label": f"{p.net} via {_mm_pt(cur)}",
                                "owner": n, "op": i})
        except (DesignError, KeyError):
            continue
    ctx.marks.clear(); ctx.marks.update(saved)
    return out


def _mm_pt(p: tuple[int, int]) -> str:
    return f"({p[0] / 1e6:g}, {p[1] / 1e6:g}) mm"


def _verify(routes: Routes, path_out: list[list[dict[str, Any]]], field: Any,
            notes: list[str]) -> list[dict[str, Any]]:
    """Check every emitted member of every path (hand legs ``.go`` / ``.to`` / ``.via`` included) against the final
    obstacle field: context pads and keepouts, the input copper the field keeps, and the copper of every EARLIER path
    that is not refused (ROUTE-VERIFY1). A path with a member inside the clearance of foreign copper is refused as a
    whole (one record per edge, the first offending member with its worst obstacle) and its copper is not returned;
    ``ROUTE_VERIFY_SHORT`` when the copper touches (gap <= copper_check.TOUCH_NM), else ``ROUTE_VERIFY_CLEARANCE``."""
    from .resolve import member_items
    from .. import copper_check
    refused: list[dict[str, Any]] = []
    gone: set[int] = set()
    for n, (p, out) in enumerate(zip(routes.paths, path_out)):
        def ignore(ob: dict[str, Any], _n: int = n) -> bool:
            o = ob.get("owner")
            return o is not None and (o >= _n or o in gone)
        for it in member_items(p.net, out):
            hit = field.clash(it, ignore)
            if hit is None:
                continue
            ob, gap, need = hit
            code = "ROUTE_VERIFY_SHORT" if gap <= copper_check.TOUCH_NM else "ROUTE_VERIFY_CLEARANCE"
            refused.append({"code": code, "edge": f"{p.net} path {n}", "net": p.net, "path": n,
                            "member": it["label"], "object": ob["label"], "gap_nm": gap, "required_nm": need})
            notes.append(f"{p.net} path {n}: refused ({code}): {it['label']} is {gap / NM:g} mm from {ob['label']}, "
                         f"needs {need / NM:g} mm; its copper is not returned")
            gone.add(n)
            break
    return refused


def compile_routes(routes: Routes, placement: Placement, *, rules: dict[str, Any] | None = None,
                   context: dict[str, Any] | None = None, copper: Iterable[dict[str, Any]] = (),
                   grid: Any = "0.05mm", margin: Any = "5mm", lock: Any = None, frozen: bool = False,
                   relock: bool = False, keep_input_copper: bool = False,
                   min_feature: Any = None) -> dict[str, Any]:
    """Resolve every path against ``placement`` and return ``{"resources": [...], "notes": [...], "nets": n}``.

    ``.auto()`` legs are solved against ``context`` (a ``pcb.routing.context`` reply: pads, keepout rows, clearance
    rules, ``board_outline_mm`` or else ``obstacle_area_mm``), the existing ``copper`` IR docs and every earlier
    path, on a ``grid`` anchored at each leg's start, within ``margin`` of the leg's box.

    ``lock`` (a ``<name>.routes.lock.json`` path, ROUTE-DSL1B3) reuses each solved leg whose input fingerprint is
    unchanged and re-solves only the others; the reply then carries ``lock`` (resolved / reused / stale / dropped leg
    ids, counts, and old vs new points of every re-solved leg). ``frozen`` refuses a stale lock with
    ``ROUTE_LOCK_STALE`` instead of re-solving; ``relock`` re-solves every leg.

    Input copper (ROUTE-DSL1B5): the copper of every net that has an ``.auto()`` leg is dropped from the field for
    ALL paths, because this run solves those nets again; the reply replaces their copper, so the caller applies it
    as a replacement of those nets. Copper of every other net stays an obstacle and is never returned.

    ``keep_input_copper`` (ROUTE-KEEP1, default off) keeps the input copper of the solved nets instead: it stays in
    the field (an obstacle for other nets, joinable by its own net, judged by the verify pass) and each solved net's
    resource lists it first, unchanged, then the new legs, so applying the reply as a replacement keeps it in place.
    A new leg that clashes with kept copper is refused per edge, never emitted as a short.

    Verify (ROUTE-VERIFY1): whenever ``context`` is given (hand-only sources too), every emitted member of path n is
    judged against pads, keepouts, kept input copper and the paths before n that were not refused, with the exact
    clearance of the copper check (a via on all layers). A path that clashes is refused whole: its copper is left out
    and ``reply["refused"]`` lists ``{code, edge, net, path, member, object, gap_nm, required_nm}`` with code
    ``ROUTE_VERIFY_SHORT`` (copper touches) or ``ROUTE_VERIFY_CLEARANCE``, plus a note. The key is absent when
    nothing is refused.

    Sub-feature fillets (COMPILE-FILLET1/2): an arc corner whose (reduced) radius, or a leg piece it would leave, is
    below ``min_feature`` (default DEFAULT_MIN_FEATURE_NM, 0.1 mm; width rules do not change it) stays a plain
    corner; ``reply["plain_corners"]`` lists ``{net, layer, at_nm, radius_nm, reason, min_feature_nm}`` (always
    present, empty when none) and each corner adds a note."""
    ctx, notes = _Ctx(placement), []
    min_feature_nm = DEFAULT_MIN_FEATURE_NM if min_feature is None else length(min_feature, "min_feature")
    locker = None
    modes = [p.mode or routes.modes.get(p.net) or routes.mode for p in routes.paths]
    if lock is not None:  # shove paths lock too (ROUTE-DSL1D-B): head and displaced legs carry their own keys
        from .route_lock import Locker, anchor_desc
        locker = Locker(lock, frozen=frozen, relock=relock)
    elif frozen or relock:
        raise DesignError("ROUTE_LOCK_MODE", "frozen / relock need compile_routes(..., lock=<name>.routes.lock.json)")
    if rules is None and context is not None:
        rules = context.get("rules")
    widths, bounds = _widths(rules), _width_bounds(rules)
    plain: dict[tuple[Any, ...], dict[str, Any]] = {}  # COMPILE-FILLET1: sub-feature arc corners made plain
    field = None
    has_auto = any(op[0] == "auto" for p in routes.paths for op in p.ops)
    if has_auto and context is None:
        raise DesignError("ROUTE_SOLVE_CONTEXT", "auto() legs need compile_routes(..., context=<pcb.routing.context "
                          "reply>) for the obstacles and clearances")
    if context is not None:  # hand-only sources get the field too: every emitted member is verified (ROUTE-VERIFY1)
        from . import resolve
        from .resolve import Field, member_items
        solved_nets = sorted({p.net for p in routes.paths if any(op[0] == "auto" for op in p.ops)})
        if keep_input_copper:
            copper = list(copper)
        field = Field(context, copper, notes if has_auto else [], replaced=[] if keep_input_copper else solved_nets)
        step, reach = length(grid, "grid"), length(margin, "margin")
    # shove (ROUTE-DSL1D-A): a path is shovable when the resolver owns all of its copper (auto legs between pinned
    # anchors, marks, vias; no hand-drawn segments) and it is not fixed; a via is pushable when declared push=True
    # between two auto legs (the anchor before it is then a hint, not a pin)
    shovable = [not p.fixed and any(op[0] == "auto" for op in p.ops) and all(op[0] in ("auto", "mark", "via")
                for op in p.ops) for p in routes.paths]
    pushable = [{i for i, op in enumerate(p.ops) if op[0] == "via" and op[3] and shovable[n] and 0 < i < len(p.ops) - 1
                 and p.ops[i - 1][0] == "auto" and p.ops[i + 1][0] == "auto"} for n, p in enumerate(routes.paths)]
    if field is not None:
        decl = _declared_vias(routes, ctx)
        for it in decl:
            it["movable"] = it["op"] in pushable[it["owner"]]
        field.add(decl)
    nths: list[int] = []
    ordinal: dict[str, int] = {}
    for p in routes.paths:
        nths.append(ordinal.get(p.net, 0)); ordinal[p.net] = nths[-1] + 1
    path_out: list[list[dict[str, Any]]] = []
    via_at: list[dict[int, tuple[int, int]]] = []  # path -> {via op index: point}
    leg_at: list[dict[int, list[tuple[int, int]]]] = []  # path -> {leg no: solved points} (springback originals)
    sprung: set[int] = set()  # paths whose last run kept part of an original leg (springback)

    def run(n: int, skip: Any = None, moves: dict[int, tuple[int, int]] | None = None, tag: str = "",
            shoved_by: str | None = None, spring: dict[int, list[tuple[int, int]]] | None = None,
            force: dict[int, list[tuple[int, int]]] | None = None) -> list[dict[str, Any]]:
        p = routes.paths[n]
        legs_out: dict[int, list[tuple[int, int]]] = {}
        sprung.discard(n)
        where = f"{p.net} path {n}"
        style = p.style or routes.style
        width = widths.get(p.net, routes.width)
        mf = min_feature_nm
        prior = [m["at_nm"] for q, o in zip(routes.paths[:n], path_out) if q.net == p.net for m in o
                 if m["kind"] == "via"]
        out: list[dict[str, Any]] = []
        vias: dict[int, tuple[int, int]] = {}
        nth, leg_no = nths[n], 0
        cur = p.start.resolve(ctx)
        solved = False
        verify = (lambda ms, _n=p.net, _w=width: next((lab for it in member_items(_n, ms) for lab in
                  [field.blocker(it["core"][1], it["core"][2], _n, it["layer"], _w / 2, skip)] if lab), None)) \
            if field is not None else None
        layer, run_ = p.layer or (ctx.marks[p.start.name][1] if isinstance(p.start, mark) else TOP), [cur]
        for i, op in enumerate(p.ops):
            kind = op[0]
            if kind == "to":
                tgt = op[1].resolve(ctx)
                run_ += _bend(cur, tgt, style, op[2] or routes.bend) + [tgt]; cur = tgt
            elif kind == "go":
                a = math.radians(op[1])
                cur = (cur[0] + round(op[2] * math.cos(a)), cur[1] + round(op[2] * math.sin(a))); run_.append(cur)
            elif kind in ("x", "y"):
                v = op[1].resolve(ctx)[0 if kind == "x" else 1] if isinstance(op[1], Anchor) else op[1]
                cur = (v, cur[1]) if kind == "x" else (cur[0], v); run_.append(cur)
            elif kind == "at":
                cur = op[1].resolve(ctx); run_.append(cur)
            elif kind == "auto":
                for k, anchor in enumerate(op[1]):
                    last = k == len(op[1]) - 1
                    tgt = moves[i + 1] if last and moves and i + 1 in moves else anchor.resolve(ctx)
                    solve = (lambda _a=cur, _b=tgt, _l=layer, _w=width, _n=p.net: resolve.solve_leg(
                        field, _a, _b, net=_n, layer=_l, width=_w, step=step, margin=reach, skip=skip))
                    orig = (spring or {}).get(leg_no)
                    if orig and tuple(orig[0]) == tuple(cur) and tuple(orig[-1]) == tuple(tgt):
                        cut = _spring_cut(field, orig, net=p.net, layer=layer, width=width, skip=skip)
                        if cut is not None:  # decided before solving, so a reused lock leg reports it too
                            sprung.add(n)
                            solve = (lambda _o=orig, _c=cut, _l=layer, _w=width, _n=p.net: _spring(
                                _o, _c, lambda a, b: resolve.solve_leg(field, a, b, net=_n, layer=_l, width=_w,
                                                                       step=step, margin=reach, skip=skip)))
                    if force is not None:  # a pair member from the pair's shoved centreline (ROUTE-DSL1D-C), leg by
                        fl = force[leg_no]  # leg (SHOVE-PAIR-ML1)
                        if tuple(fl[0]) != tuple(cur) or tuple(fl[-1]) != tuple(tgt):
                            raise DesignError("ROUTE_UNSOLVABLE", f"{where}: pair shove leg ends moved")
                        pts = [tuple(q) for q in fl]
                        if locker is not None:  # recorded like any leg; the fingerprint holds the forced geometry
                            fp = field.fingerprint(cur, tgt, net=p.net, layer=layer, width=width, step=step,
                                                   margin=reach, skip=skip)
                            fp = "sha256:" + hashlib.sha256(f"{fp}|{json.dumps([list(q) for q in pts])}".encode()
                                                            ).hexdigest()
                            pts = locker.leg(f"{p.net}#{nth}.{leg_no}>{anchor_desc(anchor)}{tag}", fp,
                                             lambda _p=pts: _p, net=p.net, layer=layer, width=width,
                                             shoved_by=shoved_by)
                    elif locker is None:
                        pts = solve()
                    else:
                        key = f"{p.net}#{nth}.{leg_no}>{anchor_desc(anchor)}{tag}"
                        fp = field.fingerprint(cur, tgt, net=p.net, layer=layer, width=width, step=step, margin=reach,
                                               skip=skip)
                        if orig:  # a springback leg also depends on the original it keeps
                            fp = "sha256:" + hashlib.sha256(f"{fp}|{json.dumps([list(q) for q in orig])}".encode()
                                                            ).hexdigest()
                        pts = locker.leg(key, fp, solve, net=p.net, layer=layer, width=width, shoved_by=shoved_by)
                    legs_out[leg_no] = [tuple(q) for q in pts]
                    leg_no += 1
                    run_ += pts[1:]; cur = tgt; solved = True
                    if not last:  # a pinned waypoint: the path passes through it, sharp
                        out += _flush(run_, layer, width, style, routes.arc_radius, where, notes, verify,
                                      mf=mf, plain=plain); run_ = [cur]
            elif kind == "mark":
                ctx.marks[op[1]] = (cur, layer)
                out += _flush(run_, layer, width, style, routes.arc_radius, where, notes, verify if solved else None,
                          mf=mf, plain=plain)
                run_ = [cur]
            elif kind == "via":
                vs = routes.vias[op[1]]
                out += _flush(run_, layer, width, style, routes.arc_radius, where, notes, verify if solved else None,
                          mf=mf, plain=plain)
                run_ = [cur]
                via = {"kind": "via", "layer": "Multi-Layer", "at_nm": list(cur), "diameter_nm": vs.diameter,
                       "hole_diameter_nm": vs.hole, "start_layer": vs.span[0], "stop_layer": vs.span[1]}
                if vs.tent:
                    via["tent_top"] = via["tent_bottom"] = True
                vias[i] = cur
                if list(cur) not in prior + [m["at_nm"] for m in out if m["kind"] == "via"]:
                    out.append(via)
                layer = op[2] or (vs.span[1] if layer == vs.span[0] else vs.span[0])
        out += _flush(run_, layer, width, style, routes.arc_radius, where, notes, verify if solved else None,
                          mf=mf, plain=plain)
        if len(via_at) > n:
            via_at[n], leg_at[n] = vias, legs_out
        else:
            via_at.append(vias); leg_at.append(legs_out)
        return out

    def items_of(n: int, out: list[dict[str, Any]]) -> list[dict[str, Any]]:
        push_pts = {via_at[n][i] for i in pushable[n] if i in via_at[n]}
        its = member_items(routes.paths[n].net, out)
        for it in its:
            is_via = it["layer"] == "Multi-Layer" and it["core"][1] == it["core"][2]
            it["owner"] = n
            it["movable"] = shovable[n] and (not is_via or tuple(it["core"][1]) in push_pts)
        return its

    def drc_subset(heads: list[tuple[str, list[dict[str, Any]]]]) -> dict[str, Any]:
        """Offline DRC subset after a shove (ROUTE-DSL1D-C): clearance of every track/arc piece of the head and the
        displaced routes against the field (nothing skipped) plus the all-layer width rule bounds."""
        checked, bad = 0, []
        for net, out in heads:
            lo, hi = bounds.get(net, (None, None))
            for it in member_items(net, out):
                if it["core"][0] != "seg":
                    continue
                checked += 1
                w = round(it["r"] * 2)
                if (lo is not None and w < lo) or (hi is not None and w > hi):
                    bad.append(f"{net} width {w / NM:g} mm outside {lo}..{hi} nm")
                    continue
                lab = field.blocker(it["core"][1], it["core"][2], net, it["layer"], it["r"])
                if lab:
                    bad.append(f"{it['label']} too close to {lab}")
        return {"checked": checked, "violations": len(bad), "first": bad[:3]}

    def pair_partner(h: int, movable: set[int]) -> int:
        net, (name, other) = routes.paths[h].net, routes.pairs[routes.paths[h].net]
        cand = [g for g, q in enumerate(routes.paths) if q.net == other]
        if len(cand) != 1 or cand[0] not in movable:
            raise DesignError("ROUTE_UNSOLVABLE", f"pair {name}: partner {other} of {net} is not one movable route "
                              "drawn before the head")
        for g in (h, cand[0]):  # auto legs joined by vias (SHOVE-PAIR-ML1); the vias stay where the author put them
            q = routes.paths[g]
            kinds = [op[0] for op in q.ops]
            if (not kinds or len(kinds) % 2 == 0 or kinds[::2] != ["auto"] * (len(kinds) // 2 + 1)
                    or kinds[1::2] != ["via"] * (len(kinds) // 2) or any(len(op[1]) != 1 for op in q.ops[::2])
                    or any(op[3] for op in q.ops[1::2]) or set(leg_at[g]) != set(range(len(kinds) // 2 + 1))):
                raise DesignError("ROUTE_UNSOLVABLE", f"pair {name}: {q.net} needs auto legs joined by vias (no "
                                  "waypoints, drawn segments or push=True vias) to shove as a pair")
        if len(routes.paths[h].ops) != len(routes.paths[cand[0]].ops):
            raise DesignError("ROUTE_UNSOLVABLE", f"pair {name}: {net} and {other} have different leg counts")
        return cand[0]

    def leg_layers(g: int) -> list[str]:
        """The layer of each auto leg of path ``g`` (a via switches like in ``run``)."""
        q = routes.paths[g]
        layer, out = q.layer or (ctx.marks[q.start.name][1] if isinstance(q.start, mark) else TOP), []
        for op in q.ops:
            if op[0] == "auto":
                out.append(layer)
            elif op[0] == "via":
                vs = routes.vias[op[1]]
                layer = op[2] or (vs.span[1] if layer == vs.span[0] else vs.span[0])
        return out

    def pair_lines(h: int, h2: int, orig: dict[int, dict[int, list[tuple[int, int]]]],
                   skip: Any) -> dict[int, dict[int, list[tuple[int, int]]]]:
        """Every leg of the pair (h, h2), leg k of one member with leg k of the other (SHOVE-PAIR-ML1): a leg pair
        the head does not block keeps its original legs; a blocked one is re-solved by ``pair_leg``. A leg that
        cannot be re-solved fails the whole pair (no partial pair)."""
        name = routes.pairs[routes.paths[h].net][0]
        la, lb = leg_layers(h), leg_layers(h2)
        multi = len(la) > 1
        out: dict[int, dict[int, list[tuple[int, int]]]] = {h: dict(orig[h]), h2: dict(orig[h2])}
        moved, free = 0, []
        for k in range(len(la)):
            if la[k] != lb[k]:
                raise DesignError("ROUTE_UNSOLVABLE", f"pair {name}: members on {la[k]} and {lb[k]}"
                                  + (f" (leg {k})" if multi else ""))
            try:
                got = pair_leg(h, h2, {h: orig[h][k], h2: orig[h2][k]}, la[k], skip)
            except DesignError as e:
                if not multi:
                    raise
                msg = str(e).split("\n")[0]
                msg = msg[len(e.code) + 2:] if msg.startswith(f"{e.code}: ") else msg
                raise DesignError(e.code, f"pair {name} leg {k}: {msg}") from e
            if got is None:
                free.append(k)
                continue
            moved += 1
            for g in (h, h2):
                out[g][k] = got[g]
        if not moved:
            raise DesignError("ROUTE_UNSOLVABLE", f"pair {name}: the head hits the pair where it is not coupled"
                              + (" (or only at its vias, which stay)" if multi else ""))
        return out

    pair_state: dict[str, Any] = {"vias": [], "block": None, "head": None}  # the pair move in hand (move_pair)

    def push_blocker(pf: _PairField, C: list[tuple[int, int]], bad: list[int], la: str, skip: Any,
                     own: tuple[str, str]) -> str | None:
        """The first non-head obstacle on the push side of a blocked pair (SHOVE-PAIR-ML3, Option A): the blocked
        centreline span, moved away from the head in grid steps up to the search margin, checked with both members
        (the pair's own nets and the head do not count)."""
        hn, hnet = pair_state["head"]
        heads = [it["core"] for k, it in enumerate(field.items) if it.get("owner") == hn and k not in field.dead]
        i = bad[len(bad) // 2]
        a, b = C[i], C[i + 1]
        mid = ((a[0] + b[0]) // 2, (a[1] + b[1]) // 2)
        foot = min((_near([c[1], c[2]], mid) for c in heads if c[0] == "seg"), default=None, key=lambda t: t[0])
        if foot is None:
            return None
        cross = (b[0] - a[0]) * (foot[2][1] - a[1]) - (b[1] - a[1]) * (foot[2][0] - a[0])
        push = -1 if cross > 0 else 1  # away from the head, as a multiple of the left normal
        for d in range(step, max(reach, step) + 1, step):
            for j in range(bad[0], bad[-1] + 1):
                p, q = C[j], C[j + 1]
                L = math.dist(p, q)
                if not L:
                    continue
                o = (-(q[1] - p[1]) / L * d * push, (q[0] - p[0]) / L * d * push)
                lab = pf.blocker((round(p[0] + o[0]), round(p[1] + o[1])), (round(q[0] + o[0]), round(q[1] + o[1])),
                                 own[0], la, 0, skip)
                if lab and not any(lab.startswith(f"{x} ") for x in (*own, hnet)):
                    return lab
        return None

    def pair_leg(h: int, h2: int, orig: dict[int, list[tuple[int, int]]], la: str,
                 skip: Any) -> dict[int, list[tuple[int, int]]] | None:
        """New legs of one leg pair of (h, h2) on layer ``la`` (ROUTE-DSL1D-C; None when the head leaves it free): the longer member is the leader; its pieces plus the
        follower's (the leader offset by the measured gap, only where the follower lies there) give the blocked
        span, padded by SPRING_PAD_NM and clamped to where both members run coupled. The centreline is re-solved
        inside the span (both members checked at +-gap/2), then offset by +-gap/2 and spliced into each member."""
        ia, ib = (h, h2) if _plen(orig[h]) >= _plen(orig[h2]) else (h2, h)
        qa, qb = routes.paths[ia], routes.paths[ib]
        name = routes.pairs[qa.net][0]
        wa, wb = widths.get(qa.net, routes.width), widths.get(qb.net, routes.width)
        A0, B0 = [tuple(q) for q in orig[ia]], [tuple(q) for q in orig[ib]]
        P = _pieces(A0, SPRING_PIECE_NM)
        bp = _pieces(B0, SPRING_PIECE_NM)
        g, si, foot = _near(P, bp[len(bp) // 2])
        a, b = P[si], P[si + 1]
        mid = bp[len(bp) // 2]
        side = 1 if (b[0] - a[0]) * (mid[1] - a[1]) - (b[1] - a[1]) * (mid[0] - a[0]) > 0 else -1
        gap = round(g)
        F = _offset(P, side * gap)
        coupled = [_near(B0, f)[0] <= PAIR_TOL_NM for f in F]
        bad = [i for i in range(len(P) - 1) if field.blocker(P[i], P[i + 1], qa.net, la, wa / 2, skip)
               or (coupled[i] and coupled[i + 1] and field.blocker(F[i], F[i + 1], qb.net, la, wb / 2, skip))]
        if not bad:
            return None
        if not any(coupled):
            raise DesignError("ROUTE_UNSOLVABLE", f"pair {name}: the head hits the pair where it is not coupled")
        k = max(1, SPRING_PAD_NM // SPRING_PIECE_NM)
        first, last = coupled.index(True), len(coupled) - 1 - coupled[::-1].index(True)
        i0, i1 = max(first, bad[0] - k), min(last, bad[-1] + 1 + k)
        if not (i0 <= bad[0] and i1 >= bad[-1] + 1 and all(coupled[i0:i1 + 1])):
            raise DesignError("ROUTE_UNSOLVABLE", f"pair {name}: the blocked span leaves the coupled section")
        half = side * gap / 2
        C = _offset(P, half)
        nrm = {}
        for i, j in ((i0, i0 + 1), (i1 - 1, i1)):
            L = math.dist(P[i], P[j])
            nrm[i if i == i0 else j] = (-(P[j][1] - P[i][1]) / L, (P[j][0] - P[i][0]) / L)
        walls, far = [], 4 * max(SPRING_PAD_NM, reach) + sum(map(abs, field.bounds or (0, 0, 0, 0)))
        for v in pair_state["vias"]:  # a via at an end of this leg: its ray points away from the span
            c = tuple(v["core"][1])
            if min(math.dist(c, e) for e in (A0[0], A0[-1], B0[0], B0[-1])) > PAIR_TOL_NM:
                continue
            e = min((C[i0], C[i1]), key=lambda t: math.dist(t, c))
            L = math.dist(c, e)
            if L:
                walls.append({"net": "", "core": ("seg", c, (round(c[0] + (c[0] - e[0]) / L * far),
                                                            round(c[1] + (c[1] - e[1]) / L * far))),
                              "r": 0, "label": f"{v['label']} (behind)"})
        pf = _PairField(field, qa.net, qb.net, half, max(wa, wb), nrm[i0], pair_state["vias"], walls)
        pf.normals = {tuple(C[i0]): nrm[i0], tuple(C[i1]): nrm[i1]}
        if pair_state["block"] is None:
            pair_state["block"] = push_blocker(pf, C, bad, la, skip, (qa.net, qb.net))
        cn = _simplify(resolve.solve_leg(pf, C[i0], C[i1], net=qa.net, layer=la, width=max(wa, wb), step=step,
                                         margin=reach, skip=skip))
        full, m = C[:i0] + cn + C[i1 + 1:], len(cn)
        oa, ob = _offset(full, -half), _offset(full, half)
        (d0, s0, _f0), (d1, s1, _f1) = _near(B0, ob[i0]), _near(B0, ob[i0 + m - 1])
        if max(d0, d1) > PAIR_TOL_NM:
            raise DesignError("ROUTE_UNSOLVABLE", f"pair {name}: the splice ends leave {qb.net}")
        return {ia: _simplify(P[:i0] + oa[i0:i0 + m] + P[i1 + 1:]),
                ib: _simplify(list(B0[:s0 + 1]) + ob[i0:i0 + m] + list(B0[s1 + 1:]))}

    def shove(n: int) -> tuple[list[dict[str, Any]], bool, dict[str, Any]]:
        """Head path ``n``: solve it with shovable routes transparent, re-route every hit one around it (pushing hit
        push=True vias, springing back to the original legs away from the head); a displaced route that cannot move
        on its own moves through the routes behind it, which are displaced in the next wave, up to max_depth waves
        (ROUTE-DSL1D-C). The result passes the offline DRC subset. Any failure falls back to walkaround with the
        reason. Returns (out, added, rec)."""
        p = routes.paths[n]
        rec: dict[str, Any] = {"net": p.net, "path": n, "status": "walkaround", "reason": "", "displaced": []}
        lim = routes.shove_limits

        def move_pair(h: int, depth: int, old: dict[int, tuple[Any, Any, Any]], movable: set[int],
                      head_id: str) -> dict[int, set[int]]:
            h2 = pair_partner(h, movable)
            name = routes.pairs[routes.paths[h].net][0]
            pair_state.update(head=(n, p.net), block=None, vias=[
                it for k, it in enumerate(field.items) if it.get("owner") in (h, h2) and k not in field.dead
                and it["layer"] == "Multi-Layer" and it["core"][1] == it["core"][2]])
            for g in (h, h2):
                old[g] = (path_out[g], dict(via_at[g]), dict(leg_at[g]))
                field.kill(g)
            try:
                return move_pair_in(h, h2, name, depth, old, movable, head_id)
            except (DesignError, _OverLimit) as e:
                lab = pair_state["block"]
                text = str(e).split("\n")[0]
                if not lab:
                    raise
                # name only the push-side blocker: drop solve_leg's own "blocked by" (and straight-leg) text
                text = f"{_PAIR_OWN_BLOCKER.sub('', text)}; blocked by {lab}"
                if isinstance(e, _OverLimit):
                    e.args = (text,)
                    raise
                text = text[len(e.code) + 2:] if text.startswith(f"{e.code}: ") else text
                raise DesignError(e.code, text) from e

        def move_pair_in(h: int, h2: int, name: str, depth: int, old: dict[int, tuple[Any, Any, Any]],
                         movable: set[int], head_id: str) -> dict[int, set[int]]:
            orig = {g: old[g][2] for g in (h, h2)}
            behind = movable - set(old)

            def place(skip: Any) -> tuple[dict[int, list[dict[str, Any]]], dict[int, int]]:
                lines = pair_lines(h, h2, orig, skip)
                outs, disps = {}, {}
                for g in (h, h2):
                    outs[g] = run(g, skip=skip, tag=f"^by{head_id}^pair", shoved_by=head_id, force=lines[g])
                    disps[g] = d = _displacement(old[g][0], outs[g])
                    if d > lim["max_displacement"]:
                        raise _OverLimit("max_displacement", d, lim["max_displacement"], f"pair {name}: "
                                         f"{routes.paths[g].net} moves {d / NM:g} mm, at most "
                                         f"{lim['max_displacement'] / NM:g} mm")
                return outs, disps

            sub: dict[int, set[int]] = {}
            nh, mh = len(notes), dict(ctx.marks)
            try:
                outs, disps = place(None)
            except (DesignError, _OverLimit):
                if depth >= lim["max_depth"] or not behind:
                    raise
                del notes[nh:]; ctx.marks.clear(); ctx.marks.update(mh)
                outs, disps = place(behind)
                for g in (h, h2):
                    for f, ks in field.hits(member_items(routes.paths[g].net, outs[g]), routes.paths[g].net,
                                            behind).items():
                        sub.setdefault(f, set()).update(ks)
            for g in (h, h2):
                field.add(items_of(g, outs[g]))
                path_out[g] = outs[g]
                before = old[g][0]
                rec["displaced"].append({"net": routes.paths[g].net, "path": g, "depth": depth, "pair": name,
                                         "length_before_nm": round(_length(before)),
                                         "length_after_nm": round(_length(outs[g])),
                                         "delta_nm": round(_length(outs[g])) - round(_length(before)),
                                         "displacement_nm": disps[g], "springback": True, "vias_moved": []})
            return sub

        movable = {h for h in range(n) if shovable[h] and routes.paths[h].net != p.net}
        if not movable:
            rec["reason"] = "no earlier resolver-owned route of another net to shove (fixed routes never move)"
            return run(n), False, rec
        saved_marks, state, nn = dict(ctx.marks), field.state(), len(notes)
        try:
            head = run(n, skip=movable, tag="^head")
        except DesignError as e:
            ctx.marks.clear(); ctx.marks.update(saved_marks); del notes[nn:]
            rec["reason"] = f"no head path even with shovable routes moved: {e.code}"
            return run(n), False, rec
        hit = field.hits(member_items(p.net, head), p.net, movable)
        if not hit:
            ctx.marks.clear(); ctx.marks.update(saved_marks); del notes[nn:]
            rec["reason"] = "the head hits no movable route (pads, keepouts, fixed routes and waypoints stay)"
            return run(n), False, rec
        head_marks = dict(ctx.marks)
        field.add(items_of(n, head))
        old: dict[int, tuple[Any, Any, Any]] = {}
        head_id = f"{p.net}#{nths[n]}"
        cur_h = n
        try:
            if len(hit) > lim["max_routes"]:
                raise _OverLimit("max_routes", len(hit), lim["max_routes"],
                                 f"the head displaces {len(hit)} routes, at most {lim['max_routes']}")
            wave, depth = hit, 1
            while wave:
                nxt: dict[int, set[int]] = {}
                for h in sorted(wave):
                    if h in old:  # displaced in an earlier wave: it already clears what it was moved for
                        continue
                    cur_h, q = h, routes.paths[h]
                    if q.net in routes.pairs:  # the pair moves as one unit (ROUTE-DSL1D-C)
                        for g, ks in move_pair(h, depth, old, movable, head_id).items():
                            nxt.setdefault(g, set()).update(ks)
                        continue
                    old[h] = (path_out[h], dict(via_at[h]), dict(leg_at[h]))
                    moves = {}
                    for k in sorted(wave[h]):
                        it = field.items[k]
                        if it["layer"] != "Multi-Layer" or it["core"][1] != it["core"][2]:
                            continue
                        i = next(i for i in sorted(pushable[h]) if via_at[h].get(i) == tuple(it["core"][1]))
                        vs = routes.vias[q.ops[i][1]]
                        field.kill(h)
                        to = field.push(tuple(it["core"][1]), net=q.net, r=vs.diameter / 2, layers=vs.span,
                                        step=step, limit=PUSH_LIMIT_NM)
                        if to is None:
                            raise DesignError("ROUTE_UNSOLVABLE", f"{q.net} via at {_mm_pt(it['core'][1])} has no "
                                              f"clear spot within {PUSH_LIMIT_NM / NM:g} mm")
                        moves[i] = to
                    field.kill(h)
                    before, orig = old[h][0], old[h][2]

                    def disp_of(after: list[dict[str, Any]]) -> int:
                        d = max([_displacement(before, after)] + [round(math.dist(old[h][1][i], t))
                                                                   for i, t in moves.items()])
                        if d > lim["max_displacement"]:
                            raise _OverLimit("max_displacement", d, lim["max_displacement"], f"{q.net} path {h} moves "
                                             f"{d / NM:g} mm, at most {lim['max_displacement'] / NM:g} mm")
                        return d

                    behind = movable - set(old) - {h}
                    sub: dict[int, set[int]] = {}
                    nh, mh = len(notes), dict(ctx.marks)
                    try:
                        after = run(h, moves=moves, tag=f"^by{head_id}", shoved_by=head_id, spring=orig)
                        disp = disp_of(after)
                    except (DesignError, _OverLimit):
                        if depth >= lim["max_depth"] or not behind:
                            raise
                        del notes[nh:]; ctx.marks.clear(); ctx.marks.update(mh)
                        after = run(h, skip=behind, moves=moves, tag=f"^by{head_id}^deep", shoved_by=head_id,
                                    spring=orig)
                        disp = disp_of(after)
                        sub = field.hits(member_items(q.net, after), q.net, behind)
                    field.add(items_of(h, after))
                    path_out[h] = after
                    rec["displaced"].append({"net": q.net, "path": h, "depth": depth,
                                             "length_before_nm": round(_length(before)),
                                             "length_after_nm": round(_length(after)),
                                             "delta_nm": round(_length(after)) - round(_length(before)),
                                             "displacement_nm": disp, "springback": h in sprung,
                                             "vias_moved": [{"from_nm": list(old[h][1][i]), "to_nm": list(t)}
                                                            for i, t in sorted(moves.items())]})
                    for g, ks in sub.items():
                        nxt.setdefault(g, set()).update(ks)
                if len(old) + len(set(nxt) - set(old)) > lim["max_routes"]:
                    k = len(old) + len(set(nxt) - set(old))
                    raise _OverLimit("max_routes", k, lim["max_routes"],
                                     f"the shove displaces {k} routes, at most {lim['max_routes']}")
                wave, depth = nxt, depth + 1
            cur_h = n
            rec["drc"] = drc_subset([(p.net, head)] + [(routes.paths[h].net, path_out[h]) for h in sorted(old)])
            if rec["drc"]["violations"]:
                raise _DrcFail("; ".join(rec["drc"]["first"]))
        except (DesignError, StopIteration, _OverLimit, _DrcFail) as e:
            field.rollback(state)
            for h, (o, va, la) in old.items():
                path_out[h], via_at[h], leg_at[h] = o, va, la
            ctx.marks.clear(); ctx.marks.update(saved_marks); del notes[nn:]
            msg = str(e)
            if isinstance(e, _OverLimit):
                rec["reason"], rec["limit"] = msg, e.info
            elif isinstance(e, _DrcFail):
                rec["reason"] = f"offline DRC after shove: {rec['drc']['violations']} violation(s): {msg}"
            else:
                rec["reason"] = (f"{routes.paths[cur_h].net} path {cur_h} cannot move around the head: "
                                 f"{msg or type(e).__name__}")
            rec["displaced"] = []
            if "drc" in rec:
                rec["drc"].pop("first", None)
            notes.append(f"{p.net} path {n}: shove fell back to walkaround: {rec['reason']}")
            return run(n), False, rec
        rec["drc"].pop("first")
        ctx.marks.clear(); ctx.marks.update(head_marks)
        rec["status"] = "shoved"
        rec["length_nm"] = round(_length(head))
        return head, True, rec

    shoves = []
    for n, p in enumerate(routes.paths):
        if field is not None and modes[n] == "shove" and any(op[0] == "auto" for op in p.ops):
            out, added, rec = shove(n)
            shoves.append(rec)
        else:
            out, added = run(n), False
        path_out.append(out)
        if field is not None and not added:
            field.add(items_of(n, out))
    refused = _verify(routes, path_out, field, notes) if field is not None else []
    members: dict[str, list[dict[str, Any]]] = {}
    kept: dict[str, list[dict[str, Any]]] = {}
    if keep_input_copper and field is not None and solved_nets:  # ROUTE-KEEP1: kept copper first, unchanged
        kept = _input_members(copper, solved_nets)
        for net in solved_nets:
            members.setdefault(net, [])
        notes.append("keep_input_copper: " + ", ".join(f"{net} {len(kept.get(net, []))} kept" for net in solved_nets))
    gone = {r["path"] for r in refused}
    for k, (p, out) in enumerate(zip(routes.paths, path_out)):
        if k not in gone:
            members.setdefault(p.net, []).extend(out)
    resources = [net_resource(net, ms) for net, ms in sorted(members.items())]
    for res in resources:  # kept members are not merged with the new legs: they stay the objects already on the board
        if res["net"] in kept:
            res["members"] = copy.deepcopy(kept[res["net"]]) + res["members"]
            res["summary"] = summary(res["members"])
    for res in resources:  # BATCH-FIX6: never emit a track lying inside a longer same-layer, same-width track
        res["members"], dropped = drop_contained(res["members"], res["grid_nm"])
        if dropped:
            res["summary"] = summary(res["members"])
            notes.append(f"{res['net']}: {dropped} track(s) inside a longer same-layer, same-width track dropped")
    reply = {"resources": resources, "notes": notes, "nets": len(resources)}
    reply["plain_corners"] = _plain_corners(plain, resources)
    if refused:
        reply["refused"] = refused
    if has_auto:
        open_ = field.open_nets({net: kept.get(net, []) + ms for net, ms in members.items()}, solved_nets)
        if open_:
            reply["open"] = open_
            notes.append("resolver: " + "; ".join(f"{o['net']} open ({len(o['islands'])} pad islands)" for o in open_))
    if shoves:
        reply["shove"] = shoves
    if locker is not None:
        reply["lock"] = locker.finish()
    return reply


def _input_members(copper: Iterable[dict[str, Any]], nets: Iterable[str]) -> dict[str, list[dict[str, Any]]]:
    """Input copper members of ``nets`` per net, in input order (IR docs or bare resources, as ``Field`` reads them)."""
    want, out = set(nets), {}
    for doc in copper:
        for res in (doc.get("resources") if isinstance(doc, dict) and "resources" in doc else [doc]):
            if res["net"] in want:
                out.setdefault(res["net"], []).extend(res.get("members") or [])
    return out


def _length(members: Iterable[dict[str, Any]]) -> float:
    tot = 0.0
    for m in members:
        if m["kind"] == "track":
            tot += math.dist(m["start_nm"], m["end_nm"])
        elif m["kind"] == "arc":
            sweep = (m["end_angle_udeg"] - m["start_angle_udeg"]) % 360_000_000 or 360_000_000
            tot += m["radius_nm"] * math.radians(sweep / 1e6)
    return tot


__all__ = ["BOTTOM", "TOP", "Anchor", "Path", "Placement", "Routes", "ViaStyle", "at", "compile_routes", "length",
           "mark", "pad"]
