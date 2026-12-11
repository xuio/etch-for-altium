"""Declared placement and rooms (IR-4): ``Board.placement()`` -> list[Place], ``Board.rooms()`` -> list[Room].

The compiler checks them against the netlist and the header outline and emits ``<board>.placement.json`` (a
declared placement, bound against the pulled board by ``etch board place``) and ``<board>.rooms.json`` (the
``pcb.room.plan`` apply form). Lengths take units (H170); every value is snapped to Altium's coordinate lattice
(1 coord = 2.54 nm) so a readback compares equal."""
from __future__ import annotations

import math
from typing import Any, Callable

from ..etch_lengths import coord_to_nm, nm_to_coord
from .core import DesignError, _caller_site, deg
from .route import length

PLACEMENT_SCHEMA = "org.etch.pcb-placement-plan"
ROOM_PLAN_SCHEMA = "org.etch.pcb-room-plan"
SIDES = {"top": (1, "eV6_TopLayer"), "bottom": (32, "eV6_BottomLayer")}
FULL_TURN_UDEG = 360_000_000


def _snap(nm: int) -> int:
    return coord_to_nm(nm_to_coord(nm))


def _snap_out(nm: float, up: bool) -> int:
    """The nearest lattice value at or below (``up=False``) / at or above (``up=True``) ``nm``."""
    edge = math.ceil(nm) if up else math.floor(nm)
    coord = -(-edge * 50 // 127) if up else edge * 50 // 127  # 1 coord = 127/50 nm
    return coord_to_nm(coord)


def _xy(x: Any, y: Any, what: str) -> list[int]:
    return [_snap(length(x, f"{what} x")), _snap(length(y, f"{what} y"))]


def _side(side: Any, what: str, code: str) -> str:
    if side not in SIDES:
        raise DesignError(code, f"{what}: side {side!r} is not one of {sorted(SIDES)}")
    return side


def _names(values: Any, what: str) -> list[str]:
    if isinstance(values, str) or not all(isinstance(v, str) and v for v in values):
        raise DesignError("ROOM_INVALID", f"{what}: give a list of non-empty strings, got {values!r}")
    return list(values)


class Place:
    """One part's declared pose: reference point (x, y) with units, rotation in degrees, side top|bottom."""

    def __init__(self, designator: str, x: Any, y: Any, rotation: Any = "0", side: str = "top"):
        if not isinstance(designator, str) or not designator:
            raise DesignError("PLACE_INVALID", f"Place designator must be a non-empty string, got {designator!r}")
        self.designator = designator
        self.at_nm = _xy(x, y, f"Place {designator}")
        self.rotation_udeg = deg(rotation) % FULL_TURN_UDEG
        self.side = _side(side, f"Place {designator}", "PLACE_INVALID")
        self.site = _caller_site()

    def ir(self) -> dict[str, Any]:
        return {"designator": self.designator, "at_nm": list(self.at_nm), "rotation_udeg": self.rotation_udeg,
                "side": self.side}


class Room:
    """A confinement room: ``rect=(x1, y1, x2, y2)``, ``polygon=[(x, y), ...]`` with units, or ``margin=`` (the
    rectangle around every member's pads plus the margin, rounded outward; needs each member placed with a
    library Footprint), members by designator and/or by hierarchy sheet (page key), on one side.
    ``component_class`` defaults to the room name."""

    def __init__(self, name: str, *, rect: Any = None, polygon: Any = None, margin: Any = None, members: Any = (),
                 sheets: Any = (), side: str = "top", component_class: str | None = None):
        if not isinstance(name, str) or not name:
            raise DesignError("ROOM_INVALID", f"Room name must be a non-empty string, got {name!r}")
        what = f"Room {name}"
        if [rect is None, polygon is None, margin is None].count(False) != 1:
            raise DesignError("ROOM_INVALID", f"{what}: give exactly one of rect=, polygon= or margin=")
        self.margin_nm: int | None = None
        if margin is not None:
            self.margin_nm = length(margin, f"{what} margin")
            if self.margin_nm < 0:
                raise DesignError("ROOM_INVALID", f"{what}: margin must not be negative")
            self.shape_kind, self.rectangle_nm, self.boundary_nm = "rectangle", None, []  # set at compile
        elif rect is not None:
            if len(rect) != 4:
                raise DesignError("ROOM_INVALID", f"{what}: rect is (x1, y1, x2, y2)")
            (ax, ay), (bx, by) = _xy(rect[0], rect[1], what), _xy(rect[2], rect[3], what)
            x1, x2, y1, y2 = min(ax, bx), max(ax, bx), min(ay, by), max(ay, by)
            if x1 == x2 or y1 == y2:
                raise DesignError("ROOM_INVALID", f"{what}: rect has no area")
            self.shape_kind, self.rectangle_nm = "rectangle", [x1, y1, x2, y2]
            self.boundary_nm = [[x1, y1], [x2, y1], [x2, y2], [x1, y2]]
        else:
            if len(polygon) < 3 or not all(len(v) == 2 for v in polygon):
                raise DesignError("ROOM_INVALID", f"{what}: polygon needs at least 3 (x, y) vertices")
            self.shape_kind, self.rectangle_nm = "polygon", None
            self.boundary_nm = [_xy(v[0], v[1], what) for v in polygon]
        self.name = name
        self.members = _names(members, f"{what} members")
        self.sheets = _names(sheets, f"{what} sheets")
        if not self.members and not self.sheets:
            raise DesignError("ROOM_INVALID", f"{what}: give members= and/or sheets=")
        self.side = _side(side, what, "ROOM_INVALID")
        if component_class is not None and (not isinstance(component_class, str) or not component_class):
            raise DesignError("ROOM_INVALID", f"{what}: component_class must be a non-empty string")
        self.component_class = component_class or name
        self.site = _caller_site()


def _inside(point: list[int], polygon: list[list[int]]) -> bool:
    """Point in a closed polygon; a point on an edge counts as inside (exact integer arithmetic)."""
    x, y = point
    inside = False
    n = len(polygon)
    for i in range(n):
        (x1, y1), (x2, y2) = polygon[i], polygon[(i + 1) % n]
        cross = (x2 - x1) * (y - y1) - (y2 - y1) * (x - x1)
        if cross == 0 and min(x1, x2) <= x <= max(x1, x2) and min(y1, y2) <= y <= max(y1, y2):
            return True
        if (y1 > y) != (y2 > y):
            # x of the edge at height y, compared without division: x < x1 + (y - y1) * (x2 - x1) / (y2 - y1)
            lhs, rhs = (x - x1) * (y2 - y1), (y - y1) * (x2 - x1)
            if (lhs < rhs) if y2 > y1 else (lhs > rhs):
                inside = not inside
    return inside


def _pad_corners(spec: dict[str, Any]) -> list[tuple[float, float]]:
    """Footprint-local corners of every pad (short form: x, y, x_size/y_size or the largest per-layer size,
    rotation_deg)."""
    from ..library_form import length_to_nm
    corners = []
    for prim in spec.get("primitives") or []:
        if prim.get("kind") != "pad":
            continue
        sizes = [(length_to_nm(prim[f"{lay}x_size"], "x_size"), length_to_nm(prim[f"{lay}y_size"], "y_size"))
                 for lay in ("", "top_", "mid_", "bottom_") if prim.get(f"{lay}x_size") is not None]
        if not sizes:
            continue
        hx, hy = max(w for w, _ in sizes) / 2, max(h for _, h in sizes) / 2
        cx, cy = length_to_nm(prim.get("x", "0mm"), "x"), length_to_nm(prim.get("y", "0mm"), "y")
        a = math.radians(float(prim.get("rotation_deg", "0")))
        c, s = math.cos(a), math.sin(a)
        corners += [(cx + dx * c - dy * s, cy + dx * s + dy * c)
                    for dx, dy in ((-hx, -hy), (hx, -hy), (hx, hy), (-hx, hy))]
    return corners


def _member_pads(place: Place, spec: dict[str, Any]) -> list[list[tuple[float, float]]]:
    """Board-coordinate corners of each pad of a placed footprint: mirror x on the bottom, rotate, translate."""
    a = math.radians(place.rotation_udeg / 1_000_000)
    c, s = math.cos(a), math.sin(a)
    mx = -1 if place.side == "bottom" else 1
    x0, y0 = place.at_nm
    pts = [(x0 + mx * x * c - y * s, y0 + mx * x * s + y * c) for x, y in _pad_corners(spec)]
    return [pts[i:i + 4] for i in range(0, len(pts), 4)]


def _hook(board: Any, name: str, kind: type, code: str) -> list[Any] | None:
    fn = getattr(board, name, None)
    if not callable(fn):
        return None
    items = fn()
    if not isinstance(items, (list, tuple)) or not all(isinstance(i, kind) for i in items):
        raise DesignError(code, f"{type(board).__name__}.{name}() must return a list of {kind.__name__}")
    return list(items)


def compile_layout(board: Any, ir: dict[str, Any], where: Callable[[Any], str],
                   natural: Callable[[str], Any], footprints: dict[str, dict[str, Any]] | None = None,
                   warnings: list[str] | None = None) -> tuple[dict[str, Any], dict[str, str]]:
    """Check ``placement()``/``rooms()`` against the compiled IR; returns (IR additions, source-map additions).
    Both are empty for a Board without the hooks, so its IR and content hash do not change. ``footprints``
    ({designator: library Footprint spec}) gives the pads of ``margin=`` rooms and of the
    ROOM_TIGHTER_THAN_MEMBERS warning, which goes to ``warnings`` (never into the IR)."""
    places = _hook(board, "placement", Place, "PLACE_INVALID")
    rooms = _hook(board, "rooms", Room, "ROOM_INVALID")
    out: dict[str, Any] = {}
    smap: dict[str, str] = {}
    if places is None and rooms is None:
        return out, smap
    designators = {row["designator"]: row for row in ir["parts"].values()}
    outline = ((ir.get("header") or {}).get("outline") or {}).get("vertices_nm")
    if outline:  # the board stores its outline on the same coordinate lattice as the parts
        outline = [[_snap(x), _snap(y)] for x, y in outline]
    findings: list[dict[str, Any]] = []

    def find(code: str, msg: str, site: Any) -> None:
        findings.append({"code": code, "message": msg, "source": where(site)})

    if places is not None:
        seen: dict[str, Place] = {}
        for p in places:
            if p.designator not in designators:
                find("PLACE_UNKNOWN_DESIGNATOR", f"Place {p.designator}: no part with this designator", p.site)
            elif p.designator in seen:
                find("PLACE_DUPLICATE", f"Place {p.designator}: placed twice (first at {where(seen[p.designator].site)})",
                     p.site)
            elif outline and not _inside(p.at_nm, outline):
                find("PLACE_OUTSIDE_OUTLINE", f"Place {p.designator}: {p.at_nm} nm is outside the board outline", p.site)
            seen.setdefault(p.designator, p)
        out["placement"] = sorted((p.ir() for p in seen.values()), key=lambda r: natural(r["designator"]))
        smap.update({f"placement.{d}": where(p.site) for d, p in seen.items()})

    if rooms is not None:
        by_sheet: dict[str, list[str]] = {}
        for d, row in designators.items():
            by_sheet.setdefault(row["sheet"], []).append(d)
        placed = {p.designator: p for p in reversed(places or [])}  # first Place wins, as for the placement
        footprints = footprints or {}
        names: dict[str, Room] = {}
        classes: dict[str, Room] = {}
        rows = []
        for r in rooms:
            if r.name in names or r.component_class in classes:
                first = names.get(r.name) or classes[r.component_class]
                find("ROOM_DUPLICATE", f"Room {r.name}: room or component class name used twice (first at "
                     f"{where(first.site)})", r.site)
                continue
            names[r.name], classes[r.component_class] = r, r
            for d in r.members:
                if d not in designators:
                    find("ROOM_MEMBER_UNKNOWN", f"Room {r.name}: member {d} is not a part designator", r.site)
            for s in r.sheets:
                if s not in by_sheet:
                    find("ROOM_SHEET_UNKNOWN", f"Room {r.name}: sheet {s!r} is not one of {sorted(by_sheet)}", r.site)
            members = set(r.members) | {d for s in r.sheets for d in by_sheet.get(s, [])}
            pads = {d: _member_pads(placed[d], footprints[d]) for d in members
                    if d in placed and d in footprints and _pad_corners(footprints[d])}
            if r.margin_nm is not None:
                unknown = sorted(members - set(pads), key=natural)
                if unknown:
                    find("ROOM_MEMBER_GEOMETRY_UNKNOWN", f"Room {r.name}: margin= needs a Place and a library "
                         f"Footprint with pads for every member; missing for {', '.join(unknown)}", r.site)
                    continue
                pts = [pt for quads in pads.values() for quad in quads for pt in quad]
                m = r.margin_nm
                x1, y1 = _snap_out(min(x for x, _ in pts) - m, False), _snap_out(min(y for _, y in pts) - m, False)
                x2, y2 = _snap_out(max(x for x, _ in pts) + m, True), _snap_out(max(y for _, y in pts) + m, True)
                r.rectangle_nm, r.boundary_nm = [x1, y1, x2, y2], [[x1, y1], [x2, y1], [x2, y2], [x1, y2]]
            elif warnings is not None:
                tight = sorted((d for d, quads in pads.items()
                                if not all(_inside([round(x), round(y)], r.boundary_nm) for q in quads for x, y in q)),
                               key=natural)
                if tight:
                    warnings.append(f"ROOM_TIGHTER_THAN_MEMBERS: Room {r.name} ({where(r.site)}): pads of "
                                    f"{', '.join(tight)} reach outside the room")
            rows.append({"name": r.name, "component_class": r.component_class, "side": r.side,
                         "shape_kind": r.shape_kind, "rectangle_nm": r.rectangle_nm, "boundary_nm": r.boundary_nm,
                         "members": sorted(members, key=natural)})
            smap[f"rooms.{r.name}"] = where(r.site)
        out["rooms"] = sorted(rows, key=lambda r: r["name"])

    if findings:
        findings.sort(key=lambda f: (f["code"], f["message"]))
        raise DesignError("DESIGN_CHECK_FAILED", f"{len(findings)} layout check finding(s)", findings)
    return out, smap


def placement_document(ir: dict[str, Any]) -> dict[str, Any]:
    """``<board>.placement.json``: the declared poses; ``etch board place`` binds them against the pulled board."""
    return {"schema": PLACEMENT_SCHEMA, "status": "declared",
            "moves": [{"designator": p["designator"], "to": {"at_nm": list(p["at_nm"]),
                                                             "rotation_udeg": p["rotation_udeg"]}, "side": p["side"]}
                      for p in ir["placement"]]}


def rooms_document(ir: dict[str, Any]) -> dict[str, Any]:
    """``<board>.rooms.json``: the ``pcb.room.plan`` apply form (every room and class as a create)."""
    rooms, classes = [], []
    for r in ir["rooms"]:
        layer_id, layer_name = SIDES[r["side"]]
        rooms.append({"action": "create", "name": r["name"], "component_class": r["component_class"],
                      "boundary_nm": [list(v) for v in r["boundary_nm"]], "shape_kind": r["shape_kind"],
                      "rectangle_nm": list(r["rectangle_nm"]) if r["rectangle_nm"] else None,
                      "constraint_layer_id": layer_id, "constraint_layer_name": layer_name, "confinement_style": 0,
                      "lock_components": False, "enabled": True})
        classes.append({"action": "create", "name": r["component_class"], "members": list(r["members"])})
    return {"schema": ROOM_PLAN_SCHEMA, "status": "planned", "rooms": rooms,
            "component_classes": sorted(classes, key=lambda c: c["name"])}
