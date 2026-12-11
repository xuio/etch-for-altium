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

import hashlib
import json
import math
from typing import Any, Iterable

from ..copper_ir import net_resource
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
NM = 1_000_000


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
        key, _, idx = name.partition("#")
        rows = self.pads.get(key) or []
        i = int(idx or 0)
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
                 modes: dict[Any, str] | None = None, shove_limits: dict[str, Any] | None = None):
        """``mode`` is the resolver mode of every path, ``modes`` per net name or per ``NetClass`` (the header's
        class object: every net of the class; a net key wins over a class key, ROUTE-DSL1D-B); ``path(mode=...)``
        wins over both. ``"shove"`` is opt-in (ROUTE-DSL1D-A). ``shove_limits`` overrides ``SHOVE_LIMITS``:
        ``max_routes`` (routes one head may displace), ``max_displacement`` (farthest a displaced route or via
        moves), ``max_depth`` (1..8: how many waves of routes behind a displaced route may move, ROUTE-DSL1D-C)."""
        self.mode = _mode(mode)
        self.modes = _modes(modes)
        self.shove_limits = _shove_limits(shove_limits)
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


def _flush(run: list[tuple[int, int]], layer: str, width: int, style: str, radius: int, where: str,
           notes: list[str], verify: Any = None) -> list[dict[str, Any]]:
    """``verify(members) -> obstacle label | None`` (solved runs): arc corners that would cut a clearance fall back to
    sharp 45-degree corners for this run, with a note."""
    if verify is not None and style in ARC_STYLES:
        out = _flush(run, layer, width, style, radius, where, notes)
        lab = verify(out)
        if lab is None:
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
    pieces = segments(mm, arc_radius=radius / NM if style in ARC_STYLES else None, notes=notes, where=where)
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


def compile_routes(routes: Routes, placement: Placement, *, rules: dict[str, Any] | None = None,
                   context: dict[str, Any] | None = None, copper: Iterable[dict[str, Any]] = (),
                   grid: Any = "0.05mm", margin: Any = "5mm", lock: Any = None, frozen: bool = False,
                   relock: bool = False) -> dict[str, Any]:
    """Resolve every path against ``placement`` and return ``{"resources": [...], "notes": [...], "nets": n}``.

    ``.auto()`` legs are solved against ``context`` (a ``pcb.routing.context`` reply: pads, keepout rows, clearance
    rules, ``board_outline_mm`` or else ``obstacle_area_mm``), the existing ``copper`` IR docs and every earlier
    path, on a ``grid`` anchored at each leg's start, within ``margin`` of the leg's box.

    ``lock`` (a ``<name>.routes.lock.json`` path, ROUTE-DSL1B3) reuses each solved leg whose input fingerprint is
    unchanged and re-solves only the others; the reply then carries ``lock`` (resolved / reused / stale / dropped leg
    ids, counts, and old vs new points of every re-solved leg). ``frozen`` refuses a stale lock with
    ``ROUTE_LOCK_STALE`` instead of re-solving; ``relock`` re-solves every leg."""
    ctx, notes = _Ctx(placement), []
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
    field = None
    if any(op[0] == "auto" for p in routes.paths for op in p.ops):
        if context is None:
            raise DesignError("ROUTE_SOLVE_CONTEXT", "auto() legs need compile_routes(..., context=<pcb.routing.context "
                              "reply>) for the obstacles and clearances")
        from . import resolve
        from .resolve import Field, member_items
        solved_nets = sorted({p.net for p in routes.paths if any(op[0] == "auto" for op in p.ops)})
        field = Field(context, copper, notes, replaced=solved_nets)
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
            shoved_by: str | None = None, spring: dict[int, list[tuple[int, int]]] | None = None) -> list[dict[str, Any]]:
        p = routes.paths[n]
        legs_out: dict[int, list[tuple[int, int]]] = {}
        sprung.discard(n)
        where = f"{p.net} path {n}"
        style = p.style or routes.style
        width = widths.get(p.net, routes.width)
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
                    if locker is None:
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
                        out += _flush(run_, layer, width, style, routes.arc_radius, where, notes, verify); run_ = [cur]
            elif kind == "mark":
                ctx.marks[op[1]] = (cur, layer)
                out += _flush(run_, layer, width, style, routes.arc_radius, where, notes, verify if solved else None)
                run_ = [cur]
            elif kind == "via":
                vs = routes.vias[op[1]]
                out += _flush(run_, layer, width, style, routes.arc_radius, where, notes, verify if solved else None)
                run_ = [cur]
                via = {"kind": "via", "layer": "Multi-Layer", "at_nm": list(cur), "diameter_nm": vs.diameter,
                       "hole_diameter_nm": vs.hole, "start_layer": vs.span[0], "stop_layer": vs.span[1]}
                if vs.tent:
                    via["tent_top"] = via["tent_bottom"] = True
                vias[i] = cur
                if list(cur) not in prior + [m["at_nm"] for m in out if m["kind"] == "via"]:
                    out.append(via)
                layer = op[2] or (vs.span[1] if layer == vs.span[0] else vs.span[0])
        out += _flush(run_, layer, width, style, routes.arc_radius, where, notes, verify if solved else None)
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

    def shove(n: int) -> tuple[list[dict[str, Any]], bool, dict[str, Any]]:
        """Head path ``n``: solve it with shovable routes transparent, re-route every hit one around it (pushing hit
        push=True vias, springing back to the original legs away from the head); a displaced route that cannot move
        on its own moves through the routes behind it, which are displaced in the next wave, up to max_depth waves
        (ROUTE-DSL1D-C). The result passes the offline DRC subset. Any failure falls back to walkaround with the
        reason. Returns (out, added, rec)."""
        p = routes.paths[n]
        rec: dict[str, Any] = {"net": p.net, "path": n, "status": "walkaround", "reason": "", "displaced": []}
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
        lim, head_id = routes.shove_limits, f"{p.net}#{nths[n]}"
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
    members: dict[str, list[dict[str, Any]]] = {}
    for p, out in zip(routes.paths, path_out):
        members.setdefault(p.net, []).extend(out)
    resources = [net_resource(net, ms) for net, ms in sorted(members.items())]
    reply = {"resources": resources, "notes": notes, "nets": len(resources)}
    if field is not None:
        open_ = field.open_nets(members, solved_nets)
        if open_:
            reply["open"] = open_
            notes.append("resolver: " + "; ".join(f"{o['net']} open ({len(o['islands'])} pad islands)" for o in open_))
    if shoves:
        reply["shove"] = shoves
    if locker is not None:
        reply["lock"] = locker.finish()
    return reply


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
