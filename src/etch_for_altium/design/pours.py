"""Declared copper pours (IR-5, H209/H210 P1): ``Board.pours()`` -> list[Pour] -> ``<board>.pours.json``.

    class Bench1R(Board):
        def pours(self):
            return [Pour("GND_BOTTOM", net="GND", layer="Bottom Layer", outline=board_margin("0.5mm"), order=1)]

A pour is a solid polygon on one copper layer and net. Its outline is either ``board_margin(<length>)`` (the header
outline inset by the margin; needs a header ``outline``) or ``polygon=[(x, y), ...]`` with units (H169). ``order``
is the pour order (1 pours first); the declared orders are 1..n, each once. Settings: ``remove_dead`` (dead copper
removal), ``remove_islands`` (Altium's island area threshold), ``neck_width`` (narrow necks below it are removed;
``None`` keeps them) and ``min_prim_length`` (Altium's minimum primitive length). Thermal relief versus direct
connect is a design rule, not a polygon property: declare ``Rule(..., "polygon-connect", ...)`` in the header.

Every length is snapped to Altium's coordinate lattice (2.54 nm) so a pull reads the same numbers back.

The emitted file holds design.pcb ``polygon`` resources (with the board-independent ``net_name`` and
``layer_name``; ``etch board place --pours`` resolves them to the pulled net address and layer id) and the
``polygon-manager`` order of the declared pours. Refusals (DesignError): POUR_INVALID (shape, type, hatch),
POUR_DUPLICATE, POUR_ORDER_INVALID, POUR_NET_UNKNOWN, POUR_LAYER_INVALID, POUR_OUTLINE_UNKNOWN (board_margin
without a header outline), POUR_MARGIN_TOO_LARGE, POUR_OUTSIDE_OUTLINE; lengths raise the etch_lengths codes.
"""
from __future__ import annotations

import hashlib
import math
from typing import Any, Callable

from ..etch_lengths import LengthError, coord_to_nm, nm_to_coord, parse_length
from .core import DesignError, _caller_site

POUR_PLAN_SCHEMA = "org.etch.pcb-pour-plan"
MANAGER_ADDRESS = "pcb/polygon-manager/main"

#: Altium's defaults for a solid signal-layer pour (TPolygonType 0 = signal, TPolygonPourOver 1 = same net,
#: TPolyHatchStyle 5 = solid); the declared settings replace the named keys.
POUR_DEFAULTS: dict[str, Any] = {
    "polygon_type": 0, "pour_over": 1, "hatch_style": 5,
    "track_width_nm": 203_200, "grid_nm": 508_000, "min_track_nm": 76_200, "border_width_nm": 0,
    "arc_approximation_nm": 12_700, "neck_width_threshold_nm": 127_000, "island_area_threshold_nm2": 1_612_996_774_451,
    "remove_dead": True, "use_octagons": False, "avoid_obstacles": True, "expand_outline": False,
    "remove_islands_by_area": True, "remove_narrow_necks": True, "clip_acute_corners": False, "mitre_corners": False,
    "draw_removed_necks": False, "draw_removed_islands": False, "draw_dead_copper": False,
    "ignore_violations": False, "auto_generate_name": False, "arc_pour_mode": False,
}


def _snap(nm: int) -> int:
    return coord_to_nm(nm_to_coord(nm))


def _len(value: Any, what: str) -> int:
    try:
        return parse_length(value, what)
    except LengthError as e:
        raise DesignError(e.code, str(e)) from None


def pour_address(name: str) -> str:
    """The design.pcb address of a declared pour (stable over renames of nothing but the name's case)."""
    return "pcb/polygon/" + hashlib.sha256(("pour:" + name.lower()).encode()).hexdigest()[:20]


class BoardMargin:
    """The header board outline inset by ``margin`` (a length with a unit)."""

    def __init__(self, margin: Any):
        self.margin_nm = _len(margin, "board_margin")
        if self.margin_nm < 0:
            raise DesignError("POUR_INVALID", f"board_margin {margin!r} is negative")


def board_margin(margin: Any) -> BoardMargin:
    return BoardMargin(margin)


class Moved:
    """A source-side ``moved`` block (POUR-MOVED1, Terraform style): the pour declared as ``from_`` is now declared as
    ``to``. Its state row is re-addressed (plan op "move", no board write for the move itself) instead of create +
    remove. Returned from a Board's ``moved()`` hook."""

    def __init__(self, from_: str, to: str):
        for key, value in (("from_", from_), ("to", to)):
            if not isinstance(value, str) or not value.strip():
                raise DesignError("POUR_MOVED_INVALID", f"moved: {key} must be a non-empty pour name, got {value!r}")
        if from_.lower() == to.lower():
            raise DesignError("POUR_MOVED_INVALID", f"moved: from_ and to name the same address ({from_!r})")
        self.from_, self.to = from_, to
        self.site = _caller_site()


class Pour:
    def __init__(self, name: str, *, net: str, layer: str, order: int, outline: BoardMargin | None = None,
                 polygon: Any = None, remove_dead: bool = True, remove_islands: bool = True,
                 neck_width: Any = "5mil", min_prim_length: Any = "3mil", hatch: str = "solid"):
        if not isinstance(name, str) or not name.strip():
            raise DesignError("POUR_INVALID", f"Pour name must be a non-empty string, got {name!r}")
        what = f"Pour {name}"
        for key, value in (("net", net), ("layer", layer)):
            if not isinstance(value, str) or not value:
                raise DesignError("POUR_INVALID", f"{what}: {key} must be a non-empty string, got {value!r}")
        if isinstance(order, bool) or not isinstance(order, int):
            raise DesignError("POUR_ORDER_INVALID", f"{what}: order must be an int, got {order!r}")
        if (outline is None) == (polygon is None):
            raise DesignError("POUR_INVALID", f"{what}: give exactly one of outline=board_margin(...) or polygon=")
        if outline is not None and not isinstance(outline, BoardMargin):
            raise DesignError("POUR_INVALID", f"{what}: outline must be board_margin(<length>)")
        if hatch != "solid":
            raise DesignError("POUR_INVALID", f"{what}: hatch {hatch!r}: only 'solid' is supported")
        for key, value in (("remove_dead", remove_dead), ("remove_islands", remove_islands)):
            if not isinstance(value, bool):
                raise DesignError("POUR_INVALID", f"{what}: {key} must be True or False")
        self.points_nm: list[list[int]] | None = None
        if polygon is not None:
            if not isinstance(polygon, (list, tuple)) or len(polygon) < 3 or not all(
                    isinstance(v, (list, tuple)) and len(v) == 2 for v in polygon):
                raise DesignError("POUR_INVALID", f"{what}: polygon needs at least 3 (x, y) vertices")
            self.points_nm = [[_snap(_len(v[0], f"{what} x")), _snap(_len(v[1], f"{what} y"))] for v in polygon]
        self.name, self.net, self.layer, self.order, self.outline = name, net, layer, order, outline
        settings = dict(POUR_DEFAULTS)
        settings["remove_dead"] = remove_dead
        settings["remove_islands_by_area"] = remove_islands
        settings["min_track_nm"] = _snap(_len(min_prim_length, f"{what} min_prim_length"))
        if settings["min_track_nm"] <= 0:
            raise DesignError("POUR_INVALID", f"{what}: min_prim_length must be positive")
        if neck_width is None:
            settings["remove_narrow_necks"] = False
        else:
            settings["neck_width_threshold_nm"] = _snap(_len(neck_width, f"{what} neck_width"))
        self.pour_settings = settings
        self.site = _caller_site()


def _area2(poly: list[list[int]]) -> int:
    return sum(x1 * y2 - x2 * y1 for (x1, y1), (x2, y2) in zip(poly, poly[1:] + poly[:1]))


def inset(outline: list[list[int]], margin_nm: int, what: str) -> list[list[int]]:
    """A closed straight-edged outline moved inward by ``margin_nm`` (mitred corners), snapped to the lattice."""
    sign = 1 if _area2(outline) > 0 else -1
    n = len(outline)
    lines = []  # each edge offset inward: point + direction
    for i in range(n):
        (x1, y1), (x2, y2) = outline[i], outline[(i + 1) % n]
        dx, dy = x2 - x1, y2 - y1
        length = math.hypot(dx, dy)
        nx, ny = -dy / length * sign, dx / length * sign   # left normal for CCW = inward
        lines.append((x1 + nx * margin_nm, y1 + ny * margin_nm, dx, dy))
    out = []
    for i in range(n):
        ax, ay, adx, ady = lines[i - 1]
        bx, by, bdx, bdy = lines[i]
        den = adx * bdy - ady * bdx
        if den == 0:   # collinear edges: the offset point of the shared vertex
            out.append([bx, by])
            continue
        t = ((bx - ax) * bdy - (by - ay) * bdx) / den
        out.append([ax + adx * t, ay + ady * t])
    result = [[_snap(round(x)), _snap(round(y))] for x, y in out]
    for i in range(n):  # every inset edge keeps its direction, else the margin swallowed it
        (x1, y1), (x2, y2) = result[i], result[(i + 1) % n]
        (ox1, oy1), (ox2, oy2) = outline[i], outline[(i + 1) % n]
        if (x2 - x1) * (ox2 - ox1) + (y2 - y1) * (oy2 - oy1) <= 0:
            raise DesignError("POUR_MARGIN_TOO_LARGE", f"{what}: margin {margin_nm} nm collapses outline edge {i}")
    if _area2(result) * sign <= 0:
        raise DesignError("POUR_MARGIN_TOO_LARGE", f"{what}: margin {margin_nm} nm leaves no area")
    return result


def compile_pours(board: Any, ir: dict[str, Any], where: Callable[[Any], str]) -> tuple[dict[str, Any], dict[str, str]]:
    """Check ``pours()`` against the compiled IR; empty for a Board without the hook (IR and hash unchanged)."""
    from .layout import _hook, _inside
    pours = _hook(board, "pours", Pour, "POUR_INVALID")
    if pours is None:
        return {}, {}
    header = ir.get("header") or {}
    outline = (header.get("outline") or {}).get("vertices_nm")
    outline = [[_snap(x), _snap(y)] for x, y in outline] if outline else None
    nets = {r["net"] for r in ir.get("netlist", []) if isinstance(r, dict) and r.get("net")}
    layers = (header.get("stackup") or {}).get("layers")
    signal = {L["name"] for L in layers if L.get("role") == "signal"} if layers else None
    findings: list[dict[str, Any]] = []

    def find(code: str, msg: str, site: Any) -> None:
        findings.append({"code": code, "message": msg, "source": where(site)})

    rows, smap, seen = [], {}, {}
    for p in pours:
        what = f"Pour {p.name}"
        if p.name.lower() in seen:
            find("POUR_DUPLICATE", f"{what}: name used twice (first at {where(seen[p.name.lower()].site)})", p.site)
            continue
        seen[p.name.lower()] = p
        if nets and p.net not in nets:
            find("POUR_NET_UNKNOWN", f"{what}: net {p.net!r} is not a net of the design", p.site)
        if signal is not None and p.layer not in signal:
            find("POUR_LAYER_INVALID", f"{what}: layer {p.layer!r} is not a signal copper layer of the stackup "
                 f"({sorted(signal)})", p.site)
        if p.outline is not None:
            if not outline:
                find("POUR_OUTLINE_UNKNOWN", f"{what}: board_margin needs a header outline", p.site)
                continue
            try:
                points = inset(outline, p.outline.margin_nm, what)
            except DesignError as e:
                find(e.code, str(e), p.site)
                continue
            shape = {"kind": "board-margin", "margin_nm": p.outline.margin_nm}
        else:
            points, shape = p.points_nm, {"kind": "polygon"}
            if outline and not all(_inside(v, outline) for v in points):
                find("POUR_OUTSIDE_OUTLINE", f"{what}: a polygon vertex is outside the board outline", p.site)
        rows.append({"name": p.name, "net": p.net, "layer": p.layer, "order": p.order, "outline": shape,
                     "boundary_nm": points, "pour_settings": dict(p.pour_settings)})
        smap[f"pours.{p.name}"] = where(p.site)
    orders = sorted(r["order"] for r in rows)
    if orders != list(range(1, len(rows) + 1)):
        find("POUR_ORDER_INVALID", f"pour orders {orders} are not 1..{len(rows)}, each once", None)
    moves = _hook(board, "moved", Moved, "POUR_MOVED_INVALID") or []
    moved, sources = [], set()
    for m in moves:
        what = f"moved({m.from_!r} -> {m.to!r})"
        if m.from_.lower() in seen:
            find("POUR_MOVED_DECLARED", f"{what}: {m.from_!r} is still a declared pour", m.site)
        elif m.to.lower() not in seen:
            find("POUR_MOVED_UNKNOWN", f"{what}: {m.to!r} is not a declared pour", m.site)
        elif m.from_.lower() in sources:
            find("POUR_MOVED_INVALID", f"{what}: {m.from_!r} is moved twice", m.site)
        else:
            sources.add(m.from_.lower())
            moved.append({"from": m.from_, "to": seen[m.to.lower()].name})
            smap[f"moved.{m.from_}"] = where(m.site)
    if findings:
        findings.sort(key=lambda f: (f["code"], f["message"]))
        raise DesignError("DESIGN_CHECK_FAILED", f"{len(findings)} pour check finding(s)", findings)
    out = {"pours": sorted(rows, key=lambda r: r["order"])}
    if moved:
        out["pours_moved"] = moved  # only with a moved() block: IR and hash of other boards unchanged
    return out, smap


def _segment(x: int, y: int) -> dict[str, Any]:
    return {"kind": "line", "vertex_nm": [x, y], "center_nm": None, "radius_nm": None,
            "start_angle_udeg": None, "end_angle_udeg": None}


def pours_document(ir: dict[str, Any]) -> dict[str, Any]:
    """``<board>.pours.json``: design.pcb polygon resources + the polygon-manager order of the declared pours."""
    polygons = [{"address": pour_address(r["name"]), "resource_type": "polygon", "net_name": r["net"],
                 "spec": {"name": r["name"], "layer_name": r["layer"], "boundary": [_segment(x, y) for x, y in r["boundary_nm"]],
                          "pour_settings": dict(r["pour_settings"]), "enabled": True, "locked": False}}
                for r in ir["pours"]]
    doc = {"schema": POUR_PLAN_SCHEMA, "status": "declared", "board": ir.get("board"), "polygons": polygons,
           "polygon_manager": {"address": MANAGER_ADDRESS, "resource_type": "polygon-manager",
                               "order": [p["address"] for p in polygons]}}
    if ir.get("pours_moved"):
        doc["moved"] = [{"from": pour_address(m["from"]), "to": pour_address(m["to"]), "from_name": m["from"],
                         "to_name": m["to"]} for m in ir["pours_moved"]]
    return doc
