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

import math
from typing import Any, Iterable

from ..copper_ir import net_resource
from ..etch_lengths import Length, LengthError, parse_length
from ..etch_routing_paths import ARC_STYLES, DIRECTIONS, legs, segments
from .core import DesignError

TOP, BOTTOM = "Top Layer", "Bottom Layer"
STYLES = ("45", "45-arc", "90", "90-arc", "any")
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
    def __init__(self, routes: "Routes", net: str, start: Anchor, layer: str, style: str | None):
        self.routes, self.net, self.start, self.layer, self.style = routes, net, start, layer, style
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

    def via(self, style: str = "default", layer: str | None = None) -> "Path":
        if style not in self.routes.vias:
            raise DesignError("VIA_STYLE_UNKNOWN", f"via({style!r}): declare it in Routes(vias={{...}})")
        self.ops.append(("via", style, layer)); return self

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
                 vias: dict[str, ViaStyle] | None = None, bend: str | None = None):
        if style not in STYLES:
            raise DesignError("ROUTE_STYLE", f"style {style!r}: one of {STYLES}")
        self.width, self.style, self.bend = length(width, "width"), style, bend
        self.arc_radius = length(arc_radius, "arc_radius")
        self.vias = dict(vias or {})
        self.paths: list[Path] = []

    def path(self, net: str, start: Anchor, layer: str | None = None, style: str | None = None) -> Path:
        """A new path of ``net``; layer defaults to the start mark's layer, else Top."""
        if style is not None and style not in STYLES:
            raise DesignError("ROUTE_STYLE", f"style {style!r}: one of {STYLES}")
        p = Path(self, net, start, layer, style)
        self.paths.append(p)
        return p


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
    for p in routes.paths:
        try:
            cur = p.start.resolve(ctx)
            for op in p.ops:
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
                                "r": routes.vias[op[1]].diameter / 2, "label": f"{p.net} via {_mm_pt(cur)}"})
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
    if lock is not None:
        from .route_lock import Locker, anchor_desc
        locker = Locker(lock, frozen=frozen, relock=relock)
    elif frozen or relock:
        raise DesignError("ROUTE_LOCK_MODE", "frozen / relock need compile_routes(..., lock=<name>.routes.lock.json)")
    ordinal: dict[str, int] = {}
    if rules is None and context is not None:
        rules = context.get("rules")
    widths = _widths(rules)
    members: dict[str, list[dict[str, Any]]] = {}
    field = None
    if any(op[0] == "auto" for p in routes.paths for op in p.ops):
        if context is None:
            raise DesignError("ROUTE_SOLVE_CONTEXT", "auto() legs need compile_routes(..., context=<pcb.routing.context "
                              "reply>) for the obstacles and clearances")
        from .resolve import Field, member_items, solve_leg
        solved_nets = sorted({p.net for p in routes.paths if any(op[0] == "auto" for op in p.ops)})
        field = Field(context, copper, notes, replaced=solved_nets)
        step, reach = length(grid, "grid"), length(margin, "margin")
        field.add(_declared_vias(routes, ctx))
    for n, p in enumerate(routes.paths):
        where = f"{p.net} path {n}"
        style = p.style or routes.style
        width = widths.get(p.net, routes.width)
        out = members.setdefault(p.net, [])
        nth, leg_no = ordinal.get(p.net, 0), 0
        ordinal[p.net] = nth + 1
        cur = p.start.resolve(ctx)
        solved, drawn = False, len(out)
        verify = (lambda ms, _n=p.net, _w=width: next((lab for it in member_items(_n, ms) for lab in
                  [field.blocker(it["core"][1], it["core"][2], _n, it["layer"], _w / 2)] if lab), None)) \
            if field is not None else None
        layer, run = p.layer or (ctx.marks[p.start.name][1] if isinstance(p.start, mark) else TOP), [cur]
        for op in p.ops:
            kind = op[0]
            if kind == "to":
                tgt = op[1].resolve(ctx)
                run += _bend(cur, tgt, style, op[2] or routes.bend) + [tgt]; cur = tgt
            elif kind == "go":
                a = math.radians(op[1])
                cur = (cur[0] + round(op[2] * math.cos(a)), cur[1] + round(op[2] * math.sin(a))); run.append(cur)
            elif kind in ("x", "y"):
                v = op[1].resolve(ctx)[0 if kind == "x" else 1] if isinstance(op[1], Anchor) else op[1]
                cur = (v, cur[1]) if kind == "x" else (cur[0], v); run.append(cur)
            elif kind == "at":
                cur = op[1].resolve(ctx); run.append(cur)
            elif kind == "auto":
                for k, anchor in enumerate(op[1]):
                    tgt = anchor.resolve(ctx)
                    solve = (lambda _a=cur, _b=tgt, _l=layer, _w=width, _n=p.net: solve_leg(
                        field, _a, _b, net=_n, layer=_l, width=_w, step=step, margin=reach))
                    if locker is None:
                        pts = solve()
                    else:
                        key = f"{p.net}#{nth}.{leg_no}>{anchor_desc(anchor)}"
                        fp = field.fingerprint(cur, tgt, net=p.net, layer=layer, width=width, step=step, margin=reach)
                        pts = locker.leg(key, fp, solve, net=p.net, layer=layer, width=width)
                    leg_no += 1
                    run += pts[1:]; cur = tgt; solved = True
                    if k < len(op[1]) - 1:  # a pinned waypoint: the path passes through it, sharp
                        out += _flush(run, layer, width, style, routes.arc_radius, where, notes, verify); run = [cur]
            elif kind == "mark":
                ctx.marks[op[1]] = (cur, layer)
                out += _flush(run, layer, width, style, routes.arc_radius, where, notes, verify if solved else None); run = [cur]
            elif kind == "via":
                vs = routes.vias[op[1]]
                out += _flush(run, layer, width, style, routes.arc_radius, where, notes, verify if solved else None); run = [cur]
                via = {"kind": "via", "layer": "Multi-Layer", "at_nm": list(cur), "diameter_nm": vs.diameter,
                       "hole_diameter_nm": vs.hole, "start_layer": vs.span[0], "stop_layer": vs.span[1]}
                if vs.tent:
                    via["tent_top"] = via["tent_bottom"] = True
                if list(cur) not in [m["at_nm"] for m in out if m["kind"] == "via"]:
                    out.append(via)
                layer = op[2] or (vs.span[1] if layer == vs.span[0] else vs.span[0])
        out += _flush(run, layer, width, style, routes.arc_radius, where, notes, verify if solved else None)
        if field is not None:
            field.add(member_items(p.net, out[drawn:]))
    resources = [net_resource(net, ms) for net, ms in sorted(members.items())]
    reply = {"resources": resources, "notes": notes, "nets": len(resources)}
    if field is not None:
        open_ = field.open_nets(members, solved_nets)
        if open_:
            reply["open"] = open_
            notes.append("resolver: " + "; ".join(f"{o['net']} open ({len(o['islands'])} pad islands)" for o in open_))
    if locker is not None:
        reply["lock"] = locker.finish()
    return reply


__all__ = ["BOTTOM", "TOP", "Anchor", "Path", "Placement", "Routes", "ViaStyle", "at", "compile_routes", "length",
           "mark", "pad"]
