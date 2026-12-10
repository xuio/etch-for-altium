"""Via stitching and shielding from a spec: a deterministic Mac-side planner over the board's copper geometry.

The planner reads one ``pcb.copper.inspect`` result (pads, vias, outline, polygons, regions, fills, tracks, arcs,
components), the vias this plan already owns (``pcb.routing.topology.inspect`` with the plan's managed prefix) and the
board's clearance rules (``pcb.board_setup.inspect``). It returns the complete desired set of etch-owned vias:

* stitching: a grid (or staggered grid) at a fixed pitch, snapped to the board origin, inside a region (the net's
  pours, one named polygon, a polygon in mm, or the board outline);
* shielding (kept as an alias of ``pcb.via_fence``): each shield row becomes a ``pcb.via_fence`` fence generator under
  the managed prefix ``<prefix>-fence``. Altium's own clearance check places those vias; the grid keeps its spacing to
  the planned fence sites, and the apply runs ``pcb.via_fence.apply`` after the grid. New callers should use
  ``pcb.via_fence`` directly (fence along a net, shield around a region).

A via is kept only when it lands fully inside poured copper of its own net on every copper layer it connects, keeps the
clearance from copper of other nets and from every pad, track, arc, via, region and fill that is not one of its own
vias, stays clear of keepouts, component bounds and the board edge. Its id is its position, so a re-plan after a pour
change only adds or removes the difference, and a plan of the applied board is empty.

The apply goes through ``pcb.routing.topology.apply`` (hash-bound, backup, rollback, save/reopen readback): the routes
are the whole desired set under the plan's managed prefix, so vias the plan no longer wants are deleted, kept vias are
noops, and an empty desired set removes the group. Each write repours only the pours its vias touch and is DRC-gated
(repour/drc guard of the native write; refused writes are restored byte-exactly).
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
from pathlib import Path
from typing import Any, Callable, Iterable

from .etch_spatial import Board, Item, item_gap, near_items

PLAN_SCHEMA = "org.etch.pcb-stitch-plan"
PLAN_VERSION = "1.0.0"
NM = 1_000_000
#: A hole in an own-net pour that lies within this distance (mm) of one of the plan's own vias (beyond the via radius)
#: is the pour's relief or connection around that via, not a void the via must avoid.
RELIEF_REACH_MM = 1.0
#: A via's pad keeps this much own-net copper around it (so its relief never opens the pour's edge).
COPPER_MARGIN_MM = 0.3
#: Two vias of one plan whose centres are closer than this are the same via (native coordinates are 2.54 nm).
SAME_POSITION_NM = 1000
#: Pour tile seams are matched on this grid (nm); both tiles of a seam carry the same native coordinates.
SEAM_SNAP_NM = 10
SPEC_FIELDS = {"net", "prefix", "via", "clearance_mm", "edge_clearance_mm", "courtyard_clearance_mm", "min_spacing_mm",
               "stitch", "shield", "present"}
STITCH_FIELDS = {"region", "pitch_mm", "pattern", "origin_mm", "layers"}
SHIELD_FIELDS = {"net", "offset_mm", "pitch_mm", "layers", "sides", "snap_mm"}
VIA_FIELDS = {"diameter_mm", "hole_mm", "start_layer", "stop_layer"}


class StitchError(ValueError):
    pass


# ----------------------------------------------------------------------------------------------- spec

def _only(value: Any, fields: set[str], where: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        raise StitchError(f"{where} must be an object")
    unknown = sorted(set(value) - fields)
    if unknown:
        raise StitchError(f"{where}: unknown field(s) {unknown}; allowed {sorted(fields)}")
    return value


def _positive(value: Any, where: str) -> float:
    if not isinstance(value, (int, float)) or isinstance(value, bool) or not value > 0:
        raise StitchError(f"{where} must be a positive number (mm)")
    return float(value)


def normalize_spec(spec: dict[str, Any]) -> dict[str, Any]:
    """The spec with every default filled in (the plan records this form)."""
    spec = _only(spec, SPEC_FIELDS, "spec")
    net = spec.get("net")
    if not isinstance(net, str) or not net:
        raise StitchError("spec.net is required (the net the vias belong to, e.g. GND)")
    via = _only(spec.get("via") or {}, VIA_FIELDS, "spec.via")
    diameter = _positive(via.get("diameter_mm"), "spec.via.diameter_mm")
    hole = _positive(via.get("hole_mm"), "spec.via.hole_mm")
    if hole >= diameter:
        raise StitchError("spec.via.hole_mm must be smaller than spec.via.diameter_mm")
    out: dict[str, Any] = {
        "net": net,
        "prefix": spec.get("prefix") or f"stitch-{net.lower()}",
        "present": bool(spec.get("present", True)),
        "via": {"diameter_mm": diameter, "hole_mm": hole, "start_layer": via.get("start_layer") or "Top Layer",
                "stop_layer": via.get("stop_layer") or "Bottom Layer"},
        "clearance_mm": None if spec.get("clearance_mm") is None else _positive(spec["clearance_mm"], "spec.clearance_mm"),
        "edge_clearance_mm": _positive(spec.get("edge_clearance_mm", 0.5), "spec.edge_clearance_mm"),
        "courtyard_clearance_mm": float(spec.get("courtyard_clearance_mm", 0.25)),
        "min_spacing_mm": None if spec.get("min_spacing_mm") is None else _positive(spec["min_spacing_mm"], "spec.min_spacing_mm"),
        "stitch": None,
        "shield": [],
    }
    if len(out["prefix"]) < 3:
        raise StitchError("spec.prefix must have at least 3 characters")
    if spec.get("stitch") is not None:
        stitch = _only(spec["stitch"], STITCH_FIELDS, "spec.stitch")
        region = stitch.get("region", "pour")
        if not (region in ("pour", "board") or (isinstance(region, dict) and (set(region) == {"polygon"} or set(region) == {"points_mm"}))):
            raise StitchError('spec.stitch.region must be "pour", "board", {"polygon": NAME} or {"points_mm": [[x, y], ...]}')
        if isinstance(region, dict) and "points_mm" in region and len(region["points_mm"]) < 3:
            raise StitchError("spec.stitch.region.points_mm needs at least 3 points")
        pattern = stitch.get("pattern", "grid")
        if pattern not in ("grid", "staggered"):
            raise StitchError('spec.stitch.pattern must be "grid" or "staggered"')
        origin = stitch.get("origin_mm", [0.0, 0.0])
        out["stitch"] = {"region": region, "pitch_mm": _positive(stitch.get("pitch_mm"), "spec.stitch.pitch_mm"), "pattern": pattern,
                         "origin_mm": [float(origin[0]), float(origin[1])]}
    for index, row in enumerate(spec.get("shield") or []):
        row = _only(row, SHIELD_FIELDS, f"spec.shield[{index}]")
        if not isinstance(row.get("net"), str) or not row["net"]:
            raise StitchError(f"spec.shield[{index}].net is required (the signal net to shield)")
        sides = row.get("sides", "both")
        if sides not in ("both", "left", "right"):
            raise StitchError(f'spec.shield[{index}].sides must be "both", "left" or "right"')
        out["shield"].append({"net": row["net"], "offset_mm": None if row.get("offset_mm") is None else _positive(row["offset_mm"], "offset_mm"),
                              "pitch_mm": _positive(row.get("pitch_mm"), f"spec.shield[{index}].pitch_mm"),
                              "layers": list(row.get("layers") or []), "sides": sides,
                              "snap_mm": _positive(row.get("snap_mm", 0.05), "snap_mm")})
    if out["present"] and out["stitch"] is None and not out["shield"]:
        raise StitchError("spec needs stitch and/or shield (or present: false to remove the group)")
    return out


def via_connect_warnings(board_setup: dict[str, Any] | None) -> list[str]:
    """Stitching vias should connect to their pour directly. With thermal reliefs the repour cuts a void around every
    via that can merge with neighbouring voids, so the copper a re-plan sees differs from the copper the plan saw."""
    if board_setup is None:
        return ["board rules not read: cannot tell whether vias connect to pours directly"]
    for rule in board_setup.get("rules") or []:
        if rule.get("kind") == "polygon-connect" and rule.get("enabled", True) and "isvia" in str(rule.get("scope1", "")).replace(" ", "").lower() \
                and (rule.get("properties") or {}).get("connect_style") == 1:
            return []
    return ["no enabled direct-connect polygon-connect rule for vias (scope1 IsVia, connect_style 1): the repour puts relief "
            "voids around the stitching vias, which can make a re-plan differ; add one with pcb.rules.apply"]


def rules_clearance_mm(board_setup: dict[str, Any] | None) -> float | None:
    """Largest gap of the board's enabled clearance rules (conservative: every scope is taken as applying)."""
    gaps = [rule.get("properties", {}).get("gap_nm") for rule in (board_setup or {}).get("rules") or []
            if rule.get("kind") == "clearance" and rule.get("enabled", True)]
    gaps = [g for g in gaps if isinstance(g, (int, float))]
    return max(gaps) / NM if gaps else None


# ----------------------------------------------------------------------------------------------- ownership

def ownership_namespace(prefix: str) -> int:
    digest = hashlib.sha256(("pcb-topology:" + prefix).encode()).digest()
    return 0x20000000 | ((int.from_bytes(digest[:2], "little") & 0x1FFF) << 16)


def ownership_index(prefix: str, route_id: str) -> int:
    """The native UnionIndex pcb.routing.topology.apply gives route `route_id` (PcbTopologyActions.OwnershipIndex)."""
    digest = hashlib.sha256(("pcb-topology-item:" + prefix + "\n" + route_id).encode()).digest()
    return ownership_namespace(prefix) | (int.from_bytes(digest[:2], "little") or 1)


def _route_id(net: str, x_nm: int, y_nm: int, k: int) -> str:
    base = f"{net}@{x_nm},{y_nm}"
    return base if k == 0 else f"{base}#{k}"


# ----------------------------------------------------------------------------------------------- geometry helpers

def _ring(contour: dict[str, Any]) -> list[tuple[float, float]]:
    return [(float(p[0]), float(p[1])) for p in contour.get("points_mm") or [] if p and p[0] is not None and p[1] is not None]


def _edge_distance(x: float, y: float, rings: Iterable[list[tuple[float, float]]]) -> float:
    best = math.inf
    for ring in rings:
        n = len(ring)
        for i in range(n):
            ax, ay = ring[i]
            bx, by = ring[(i + 1) % n]
            dx, dy = bx - ax, by - ay
            length2 = dx * dx + dy * dy
            t = 0.0 if length2 == 0 else max(0.0, min(1.0, ((x - ax) * dx + (y - ay) * dy) / length2))
            best = min(best, math.hypot(x - ax - t * dx, y - ay - t * dy))
    return best


def _inside_ring(x: float, y: float, ring: list[tuple[float, float]]) -> bool:
    inside = False
    n = len(ring)
    for i in range(n):
        x1, y1 = ring[i]
        x2, y2 = ring[(i + 1) % n]
        if (y1 > y) != (y2 > y) and x < (x2 - x1) * (y - y1) / (y2 - y1) + x1:
            inside = not inside
    return inside


def _area2(ring: list[tuple[Any, Any]]) -> float:
    return sum(x1 * y2 - x2 * y1 for (x1, y1), (x2, y2) in zip(ring, ring[1:] + ring[:1]))


def _box(ring: list[tuple[float, float]]) -> tuple[tuple[float, float, float, float], list[tuple[float, float]]]:
    xs, ys = [p[0] for p in ring], [p[1] for p in ring]
    return (min(xs), min(ys), max(xs), max(ys)), ring


def _in_boxed(x: float, y: float, boxed: tuple[tuple[float, float, float, float], list[tuple[float, float]]]) -> bool:
    (x1, y1, x2, y2), ring = boxed
    return x1 <= x <= x2 and y1 <= y <= y2 and _inside_ring(x, y, ring)


def _on_line(axis: int, c: int, fixed: int) -> tuple[int, int]:
    return (c, fixed) if axis == 0 else (fixed, c)


def _merge_tiles(pieces: list[dict[str, Any]]) -> list[tuple[list, list]] | None:
    """One pour's pieces with Altium's tile seams dissolved: [(outer rings, hole rings)] per copper area, each hole under
    the smallest outer around it. Altium returns a poured polygon as a mosaic of tiles cut along straight horizontal
    and vertical seams; a void a seam runs through is then a notch in two tiles, not a hole, so the relief test cannot
    see it (MixSig4L re-plan: 69 of 311 own vias next to a seam planned for deletion). Edges on a shared seam are split
    at each other's vertices and cancel out; the rest re-links into rings (outers counter-clockwise, holes clockwise).
    None when the edges do not close into rings: the caller then keeps the pieces as they are."""
    step = SEAM_SNAP_NM / NM
    edges: dict[tuple, int] = {}
    for piece in pieces:
        for contour in piece.get("contours") or []:
            pts = [(round(x / step), round(y / step)) for x, y in _ring(contour)]
            pts = [p for i, p in enumerate(pts) if p != pts[i - 1]]
            area = _area2(pts) if len(pts) >= 3 else 0
            if area == 0:
                continue
            if (area > 0) == bool(contour.get("hole")):
                pts.reverse()
            for edge in zip(pts, pts[1:] + pts[:1]):
                edges[edge] = edges.get(edge, 0) + 1
    cuts: dict[tuple[int, int], set[int]] = {}
    for u, v in edges:
        for axis in (0, 1):
            if u[1 - axis] == v[1 - axis]:
                cuts.setdefault((axis, u[1 - axis]), set()).update((u[axis], v[axis]))
    split: dict[tuple, int] = {}
    for (u, v), n in edges.items():
        parts = [(u, v)]
        for axis in (0, 1):
            if u[1 - axis] == v[1 - axis]:
                fixed, (lo, hi) = u[1 - axis], sorted((u[axis], v[axis]))
                inner = sorted(c for c in cuts[(axis, fixed)] if lo < c < hi)
                if inner:
                    seq = [u[axis]] + (inner if u[axis] < v[axis] else inner[::-1]) + [v[axis]]
                    parts = [(_on_line(axis, a, fixed), _on_line(axis, b, fixed)) for a, b in zip(seq, seq[1:])]
                break
        for part in parts:
            split[part] = split.get(part, 0) + n
    for u, v in list(split):
        both = min(split[(u, v)], split.get((v, u), 0))
        if both:
            split[(u, v)] -= both
            split[(v, u)] -= both
    out: dict[tuple[int, int], list[tuple[int, int]]] = {}
    for (u, v), n in split.items():
        out.setdefault(u, []).extend([v] * n)
    total = sum(split.values())
    rings: list[list[tuple[float, float]]] = []
    while (start := next((p for p, targets in out.items() if targets), None)) is not None:
        ring, here = [], start
        while True:
            targets = out.get(here)
            if not targets or len(ring) > total:
                return None
            ring.append(here)
            here = targets.pop()
            if here == start:
                break
        rings.append([(x * step, y * step) for x, y in ring])
    outers = sorted((r for r in rings if _area2(r) > 0), key=lambda r: abs(_area2(r)))
    if not outers:
        return None
    areas: list[tuple[list, list]] = [([outer], []) for outer in outers]
    for hole in (r for r in rings if _area2(r) < 0):
        home = next((i for i, outer in enumerate(outers) if _inside_ring(hole[0][0], hole[0][1], outer)), len(outers) - 1)
        areas[home][1].append(hole)
    return areas


def _circle_box_gap(x: float, y: float, r: float, box: list[float]) -> float:
    dx = max(box[0] - x, 0.0, x - box[2])
    dy = max(box[1] - y, 0.0, y - box[3])
    return math.hypot(dx, dy) - r


def _copper_span(stack: list[dict[str, Any]], start: str, stop: str) -> list[str]:
    names = [entry.get("name") for entry in stack]
    lowered = [str(n).lower() for n in names]
    try:
        a, b = lowered.index(start.lower()), lowered.index(stop.lower())
    except ValueError:
        raise StitchError(f"via layers {start!r}..{stop!r} not in the layer stack {names}") from None
    a, b = min(a, b), max(a, b)
    return [names[i] for i in range(a, b + 1) if stack[i].get("kind") in (None, "signal", "copper", "plane")]


# ----------------------------------------------------------------------------------------------- planner

class _Site:
    """Everything the per-candidate test needs, built once per plan."""

    def __init__(self, geometry: dict[str, Any], spec: dict[str, Any], own: list[tuple[float, float]],
                 component_bounds: list[list[float]] | None = None):
        self.spec = spec
        self.net = spec["net"]
        self.r = spec["via"]["diameter_mm"] / 2
        self.clearance = spec["clearance_mm"]
        stack = geometry.get("layer_stack") or []
        self.layers = _copper_span(stack, spec["via"]["start_layer"], spec["via"]["stop_layer"])
        self.plane_layers = [entry.get("name") for entry in stack if entry.get("name") in self.layers and entry.get("kind") == "plane"]
        self.own = own
        # The board without the plan's own vias: they are neither obstacles nor reasons to move.
        trimmed = dict(geometry)
        trimmed["vias"] = [via for via in geometry.get("vias") or [] if not self._is_own(via.get("x_mm"), via.get("y_mm"))]
        self.board = Board(trimmed)
        # per layer: (outer rings, hole rings) of each poured area of the net (tile seams dissolved), each ring with its
        # bounding box; own-via relief holes left out
        self.pours: dict[str, list[tuple[list, list]]] = {layer: [] for layer in self.layers}
        for polygon in geometry.get("polygons") or []:
            if polygon.get("net") == self.net and polygon.get("layer") in self.pours:
                pieces = polygon.get("pieces") or []
                areas = _merge_tiles(pieces) if len(pieces) > 1 else None
                if areas is None:
                    areas = []
                    for piece in pieces:
                        rings = [(bool(c.get("hole")), _ring(c)) for c in piece.get("contours") or [] if len(_ring(c)) >= 3]
                        areas.append(([ring for hole, ring in rings if not hole], [ring for hole, ring in rings if hole]))
                for outers, holes in areas:
                    self.pours[polygon["layer"]].append(([_box(ring) for ring in outers],
                                                         [_box(ring) for ring in holes if not self._relief_hole(ring)]))
        outline = geometry.get("outline") or {}
        self.outline = [(bool(c.get("hole")), _ring(c)) for c in outline.get("contours") or [] if len(_ring(c)) >= 3]
        for cutout in outline.get("cutouts") or []:
            for contour in cutout.get("contours") or [cutout]:
                if len(_ring(contour)) >= 3:
                    self.outline.append((True, _ring(contour)))
        if not any(not hole for hole, _ in self.outline):
            raise StitchError("the geometry has no closed board outline (include outline)")
        self.keepouts = self._keepouts(geometry)
        # Courtyards: the MCAD component bounds when given (pads + body, no designator/comment text), else the
        # copper inspect BoundingRectangle (which also spans the component's text: conservative).
        self.components = component_bounds if component_bounds is not None else \
            [row.get("bounds_mm") for row in geometry.get("components") or [] if row.get("bounds_mm")]

    def _is_own(self, x: Any, y: Any) -> bool:
        if x is None or y is None:
            return False
        return any(abs(x - ox) * NM <= SAME_POSITION_NM and abs(y - oy) * NM <= SAME_POSITION_NM for ox, oy in self.own)

    def _relief_hole(self, ring: list[tuple[float, float]]) -> bool:
        """A pour hole the repour cut around one of the plan's own vias (its relief or connect void; it may have merged
        with a neighbouring clearance void): it has a vertex within the relief reach of an own via."""
        reach = self.r + RELIEF_REACH_MM
        return any(math.hypot(px - ox, py - oy) <= reach for px, py in ring for ox, oy in self.own)

    def _keepouts(self, geometry: dict[str, Any]) -> list[Item]:
        items: list[Item] = []
        span = {layer.lower() for layer in self.layers}

        def applies(layer: str | None) -> bool:
            return layer is None or layer.lower() in span or "keep" in layer.lower()
        for kind in ("regions", "fills"):
            for row in geometry.get(kind) or []:
                if row.get("keepout") and applies(row.get("layer")):
                    rings = [c for c in row.get("contours") or [] if len(_ring(c)) >= 3]
                    strokes = [(a[0], a[1], b[0], b[1], 0.0) for c in rings for ring in [_ring(c)] for a, b in zip(ring, ring[1:] + ring[:1])]
                    if strokes:
                        items.append(Item("keepout", None, row.get("layer") or "", row.get("unique_id") or "?", strokes, rings))
        for row in geometry.get("tracks") or []:
            if row.get("keepout") and applies(row.get("layer")) and row.get("start_mm") and row.get("end_mm"):
                (x1, y1), (x2, y2) = row["start_mm"], row["end_mm"]
                items.append(Item("keepout", None, row.get("layer") or "", row.get("unique_id") or "?", [(x1, y1, x2, y2, (row.get("width_mm") or 0) / 2)]))
        for row in geometry.get("arcs") or []:
            if row.get("keepout") and applies(row.get("layer")) and row.get("center_mm"):
                from .etch_spatial import arc_chords
                pts = arc_chords(row["center_mm"][0], row["center_mm"][1], row["radius_mm"], row["start_deg"], row["end_deg"])
                half = (row.get("width_mm") or 0) / 2
                items.append(Item("keepout", None, row.get("layer") or "", row.get("unique_id") or "?",
                                  [(pts[i][0], pts[i][1], pts[i + 1][0], pts[i + 1][1], half) for i in range(len(pts) - 1)]))
        return items

    def in_copper(self, layer: str, x: float, y: float) -> bool:
        """Is (x, y) in poured own-net copper on `layer`? Altium returns a pour as a mosaic of pieces that share
        straight seams, so the test runs over the union of the pieces; relief holes of own vias count as copper."""
        for outers, holes in self.pours.get(layer) or []:
            if any(_in_boxed(x, y, ring) for ring in outers) and not any(_in_boxed(x, y, ring) for ring in holes):
                return True
        return False

    def copper_under(self, layer: str, x: float, y: float) -> bool:
        """The whole via pad plus COPPER_MARGIN_MM lies in own-net copper: sampled on two rings (angles offset so no
        sample sits on a horizontal or vertical seam) and at the centre."""
        outer = self.r + COPPER_MARGIN_MM
        points = [(outer, (i + 0.5) * 360 / 24) for i in range(24)] + [(outer / 2, (i + 0.25) * 360 / 12) for i in range(12)]
        return all(self.in_copper(layer, x + d * math.cos(math.radians(a)), y + d * math.sin(math.radians(a))) for d, a in points)

    def reject(self, x: float, y: float) -> str | None:
        """None when a via at (x, y) mm is allowed, else the first reason it is not."""
        r, clearance = self.r, self.clearance
        inside = [ring for hole, ring in self.outline if not hole and _inside_ring(x, y, ring)]
        if not inside or any(hole and _inside_ring(x, y, ring) for hole, ring in self.outline):
            return "outside-board"
        if _edge_distance(x, y, (ring for _, ring in self.outline)) < r + self.spec["edge_clearance_mm"]:
            return "board-edge"
        for box in self.components:
            if _circle_box_gap(x, y, r, box) < self.spec["courtyard_clearance_mm"]:
                return "component"
        probe = Item("via", self.net, "", "candidate", [(x, y, x, y, r)])
        for keepout in self.keepouts:
            if item_gap(probe, keepout)[0] < clearance:
                return "keepout"
        for layer in self.layers:
            if layer in self.plane_layers:
                continue  # an internal plane connects through its own plane assignment
            if not self.copper_under(layer, x, y):
                return f"no-own-copper:{layer}"
            probe.layer = layer
            box = (x - r - clearance, y - r - clearance, x + r + clearance, y + r + clearance)
            for item in near_items(self.board, layer, box):
                if item.kind == "pour" and item.net == self.net:
                    continue
                if item_gap(probe, item)[0] < clearance:
                    return f"clearance:{item.kind}"
        return None


def _nm(value: float) -> int:
    return int(round(value * NM))


def fence_prefix(prefix: str) -> str:
    """The pcb.via_fence managed prefix of a stitch group's shield rows."""
    return f"{prefix}-fence"


def fence_generators(spec: dict[str, Any], geometry: dict[str, Any] | None = None) -> list[dict[str, Any]]:
    """The pcb.via_fence generators of a normalized spec's shield rows: one fence per row and layer, vias of spec.net
    along the row's signal net. Without offset_mm the offset is half the widest track/arc of that net plus the
    clearance plus the via radius (so the spec's clearance must be resolved first)."""
    if not spec["present"]:
        return []
    via, out = spec["via"], []
    for row in spec["shield"]:
        for layer in row["layers"] or [None]:
            offset = row["offset_mm"]
            if offset is None:
                if spec["clearance_mm"] is None:
                    raise StitchError("a shield row without offset_mm needs clearance_mm or an enabled clearance rule")
                widths = [item.get("width_mm") or 0.0 for kind in ("tracks", "arcs") for item in (geometry or {}).get(kind) or []
                          if item.get("copper") and item.get("net") == row["net"] and (layer is None or str(item.get("layer")).lower() == layer.lower())]
                if not widths:
                    raise StitchError(f"shield net {row['net']!r} has no copper tracks or arcs on the chosen layers")
                offset = max(widths) / 2 + spec["clearance_mm"] + via["diameter_mm"] / 2
            generator_id = f"shield-{row['net']}" + (f"@{layer}" if layer else "")
            if any(g["id"] == generator_id for g in out):
                raise StitchError(f"two shield rows for net {row['net']!r} on the same layers")
            out.append({"id": generator_id, "kind": "fence", "net": spec["net"],
                        "via": {"diameter_nm": _nm(via["diameter_mm"]), "hole_nm": _nm(via["hole_mm"])},
                        "pitch_nm": _nm(row["pitch_mm"]), "offset_nm": _nm(offset),
                        "along": {"net": row["net"], **({"layer": layer} if layer else {})}, "sides": row["sides"],
                        "start_layer": via["start_layer"], "stop_layer": via["stop_layer"]})
    return out


def _region_test(geometry: dict[str, Any], region: Any) -> Callable[[float, float], bool]:
    if region == "pour" or region == "board":
        return lambda x, y: True  # pour: the own-copper test decides; board: the outline test decides
    if "points_mm" in region:
        ring = [(float(p[0]), float(p[1])) for p in region["points_mm"]]
        return lambda x, y: _inside_ring(x, y, ring)
    named = [p for p in geometry.get("polygons") or [] if p.get("name") == region["polygon"]]
    if not named:
        raise StitchError(f"polygon {region['polygon']!r} not in the geometry")
    rings = [_ring(c) for p in named for piece in p.get("pieces") or [] for c in piece.get("contours") or [] if not c.get("hole")]
    return lambda x, y: any(_inside_ring(x, y, ring) for ring in rings if len(ring) >= 3)


def _grid_candidates(geometry: dict[str, Any], stitch: dict[str, Any], site: _Site) -> list[tuple[float, float]]:
    pitch = stitch["pitch_mm"]
    ox, oy = stitch["origin_mm"]
    if stitch["region"] == "pour" or (isinstance(stitch["region"], dict) and "polygon" in stitch["region"]):
        xs = [p[0] for layer in site.pours.values() for outers, _ in layer for _bounds, ring in outers for p in ring]
        ys = [p[1] for layer in site.pours.values() for outers, _ in layer for _bounds, ring in outers for p in ring]
    else:
        xs = [p[0] for hole, ring in site.outline if not hole for p in ring]
        ys = [p[1] for hole, ring in site.outline if not hole for p in ring]
    if not xs:
        raise StitchError(f"net {site.net} has no poured copper on {site.layers}: pour first (pcb.maintenance.run repour-all)")
    inside = _region_test(geometry, stitch["region"])
    out = []
    j0, j1 = math.floor((min(ys) - oy) / pitch), math.ceil((max(ys) - oy) / pitch)
    for j in range(j0, j1 + 1):
        shift = pitch / 2 if stitch["pattern"] == "staggered" and j % 2 else 0.0
        i0, i1 = math.floor((min(xs) - ox - shift) / pitch), math.ceil((max(xs) - ox - shift) / pitch)
        for i in range(i0, i1 + 1):
            x, y = ox + shift + i * pitch, oy + j * pitch
            if inside(x, y):
                out.append((x, y))
    return out


def plan(geometry: dict[str, Any], spec: dict[str, Any], *, owned: list[dict[str, Any]] | None = None,
         board_setup: dict[str, Any] | None = None, mcad: dict[str, Any] | None = None,
         source: dict[str, Any] | None = None, fence: dict[str, Any] | None = None) -> dict[str, Any]:
    """The complete desired via set and the change list against the vias the prefix owns now.

    fence: the shield rows' pcb.via_fence plan ({managed_prefix, generators, changes}, changes from a ``full`` plan
    with sites_nm); required when the spec has shield rows.

    geometry: pcb.copper.inspect result (board frame, mm); owned: pcb.routing.topology.inspect routes of the prefix
    (absolute at_nm, ownership_index); board_setup: pcb.board_setup.inspect result (clearance rules); mcad:
    pcb.mcad.inspect result (component bounds_nm, absolute) for the courtyard test."""
    spec = normalize_spec(spec)
    if spec["clearance_mm"] is None:
        spec["clearance_mm"] = rules_clearance_mm(board_setup)
        if spec["clearance_mm"] is None:
            raise StitchError("no clearance_mm in the spec and no enabled clearance rule on the board")
    if spec["min_spacing_mm"] is None:
        spec["min_spacing_mm"] = round(spec["via"]["diameter_mm"] + spec["clearance_mm"], 6)
    if geometry.get("frame", "board") != "board":
        raise StitchError("the geometry must be in the board frame (pcb.copper.inspect default)")
    origin = geometry.get("board_origin_nm") or [0, 0]
    owned_vias = []
    for route in owned or []:
        detail = next((route[k] for k in ("geometry", "detail") if isinstance(route.get(k), dict)), route)
        at = detail.get("at_nm") or route.get("at_nm")
        if (route.get("family") or detail.get("family") or "via") != "via" or not at:
            continue
        owned_vias.append({"ownership_index": route.get("ownership_index"), "x_nm": int(at[0]) - int(origin[0]), "y_nm": int(at[1]) - int(origin[1])})
    own_xy = [(v["x_nm"] / NM, v["y_nm"] / NM) for v in owned_vias]
    bounds = None
    if mcad is not None:
        bounds = [[(c["bounds_nm"][0] - origin[0]) / NM, (c["bounds_nm"][1] - origin[1]) / NM, (c["bounds_nm"][2] - origin[0]) / NM,
                   (c["bounds_nm"][3] - origin[1]) / NM] for c in mcad.get("components") or [] if c.get("bounds_nm")]
    site = _Site(geometry, spec, own_xy, bounds)

    wanted: list[tuple[int, int, str]] = []          # (x_nm, y_nm, kind) in board frame
    skipped: dict[str, int] = {}
    min_gap = spec["min_spacing_mm"]
    accepted: list[tuple[float, float]] = []

    def consider(points: list[tuple[float, float]], kind: str) -> None:
        for x, y in points:
            reason = site.reject(x, y)
            if reason is None and any(math.hypot(x - ax, y - ay) < min_gap - 1e-9 for ax, ay in accepted):
                reason = "spacing"
            if reason is not None:
                key = reason.split(":")[0] if kind == "grid" else f"shield-{reason.split(':')[0]}"
                skipped[key] = skipped.get(key, 0) + 1
                continue
            accepted.append((x, y))
            wanted.append((int(round(x * NM)), int(round(y * NM)), kind))

    if spec["present"] and spec["shield"] and fence is None:
        raise StitchError("shield rows are planned by pcb.via_fence: plan on the host (etch pcb stitch plan) so its sites are known")
    fence_rows = [{k: v for k, v in row.items() if k != "sites_nm"} for row in (fence or {}).get("changes") or []]
    fence_sites = [((int(x) - int(origin[0])) / NM, (int(y) - int(origin[1])) / NM)
                   for row in (fence or {}).get("changes") or [] for x, y in row.get("sites_nm") or []]
    accepted.extend(fence_sites)          # the fence's vias: the grid keeps the minimum spacing to them
    if spec["present"] and spec["stitch"] is not None:
        consider(_grid_candidates(geometry, spec["stitch"], site), "grid")
    wanted.sort()

    # Ids: position-based; a 16-bit ownership collision takes the next suffix. Kept vias keep the suffix they have.
    prefix, net = spec["prefix"], spec["net"]
    by_position = {(v["x_nm"], v["y_nm"]): v for v in owned_vias}
    used: set[int] = set()
    assigned: dict[tuple[int, int], str] = {}

    def owned_at(x: int, y: int) -> dict[str, Any] | None:
        hit = by_position.get((x, y))
        if hit is not None:
            return hit
        return next((v for v in owned_vias if abs(v["x_nm"] - x) <= SAME_POSITION_NM and abs(v["y_nm"] - y) <= SAME_POSITION_NM), None)
    for x, y, _kind in wanted:
        hit = owned_at(x, y)
        if hit is None:
            continue
        for k in range(8):
            if ownership_index(prefix, _route_id(net, x, y, k)) == hit["ownership_index"]:
                assigned[(x, y)] = _route_id(net, x, y, k)
                used.add(hit["ownership_index"])
                break
    for x, y, _kind in wanted:
        if (x, y) in assigned:
            continue
        k = 0
        while ownership_index(prefix, _route_id(net, x, y, k)) in used:
            k += 1
        assigned[(x, y)] = _route_id(net, x, y, k)
        used.add(ownership_index(prefix, assigned[(x, y)]))

    via = spec["via"]
    vias = []
    routes = []
    for x, y, kind in wanted:
        route_id = assigned[(x, y)]
        vias.append({"id": route_id, "kind": kind, "x_mm": x / NM, "y_mm": y / NM, "ownership_index": ownership_index(prefix, route_id)})
        routes.append({"id": route_id, "family": "via", "properties": {
            "net_name": net, "at_nm": [x + int(origin[0]), y + int(origin[1])], "diameter_nm": int(round(via["diameter_mm"] * NM)),
            "hole_diameter_nm": int(round(via["hole_mm"] * NM)), "start_layer": via["start_layer"], "stop_layer": via["stop_layer"], "locked": False}})
    desired_index = {v["ownership_index"] for v in vias}
    owned_index = {v["ownership_index"] for v in owned_vias}
    create = [v["id"] for v in vias if v["ownership_index"] not in owned_index]
    delete = sorted(v["ownership_index"] for v in owned_vias if v["ownership_index"] not in desired_index)
    value = {
        "schema": PLAN_SCHEMA, "version": PLAN_VERSION,
        "source": source or {},
        "spec": spec,
        "spec_sha256": hashlib.sha256(json.dumps(spec, sort_keys=True, separators=(",", ":")).encode()).hexdigest(),
        "managed_prefix": prefix,
        "board_origin_nm": [int(origin[0]), int(origin[1])],
        "layers": site.layers,
        "courtyards": "mcad component bounds" if bounds is not None else "copper inspect component bounds",
        "counts": {"desired": len(vias) + len(fence_sites), "grid": sum(1 for v in vias if v["kind"] == "grid"), "shield": len(fence_sites),
                   "owned": len(owned_vias), "create": len(create), "delete": len(delete), "keep": len(vias) - len(create)},
        "skipped": dict(sorted(skipped.items())),
        "warnings": via_connect_warnings(board_setup),
        "changes": {"create": create, "delete": delete},
        "fence": None if fence is None else {"managed_prefix": fence["managed_prefix"], "generators": fence["generators"], "changes": fence_rows},
        "empty": not create and not delete and all(row.get("op") == "noop" for row in fence_rows),
        "vias": vias,
        "routes": routes,
    }
    value["plan_sha256"] = plan_hash(value)
    return value


def plan_hash(value: dict[str, Any]) -> str:
    body = {k: v for k, v in value.items() if k != "plan_sha256"}
    return hashlib.sha256(json.dumps(body, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


# ----------------------------------------------------------------------------------------------- host plumbing

def _result(value: Any) -> Any:
    return value.get("result", value) if isinstance(value, dict) else value


def _hash_of(bridge: Any, path: str) -> str:
    from . import etch_daily
    digest = etch_daily.Stager(bridge, etch_daily.load_settings()).remote_sha256(path)
    if digest is None:
        raise StitchError(f"{path} not found on the host")
    return digest.lower().removeprefix("sha256:")


def host_plan(bridge: Any, path: str, spec: dict[str, Any]) -> dict[str, Any]:
    from .etch_spatial import GEOMETRY_INCLUDE
    normalized = normalize_spec(spec)
    prefix = normalized["prefix"]
    sha = _hash_of(bridge, path)
    geometry = _result(bridge.call("pcb.copper.inspect", {"path": path, "include": GEOMETRY_INCLUDE, "limit": 200000}))
    if geometry.get("read_only_unchanged") is not True or geometry.get("truncated"):
        raise StitchError("the PcbDoc has unsaved edits or the geometry is truncated: save/close it and plan again")
    owned = _result(bridge.call("pcb.routing.topology.inspect", {"path": path, "managed_prefix": prefix}))
    setup = _result(bridge.call("pcb.board_setup.inspect", {"path": path}))
    mcad = _result(bridge.call("pcb.mcad.inspect", {"path": path}))
    if normalized["clearance_mm"] is None:
        normalized["clearance_mm"] = rules_clearance_mm(setup)
    generators = fence_generators(normalized, geometry)
    fenced = _result(bridge.call("pcb.via_fence.plan", {"path": path, "managed_prefix": fence_prefix(prefix), "generators": generators, "full": True}))
    fence = {"managed_prefix": fence_prefix(prefix), "generators": generators, "changes": fenced.get("changes") or []}
    if _hash_of(bridge, path) != sha:
        raise StitchError("the PcbDoc changed while it was read: plan again")
    return plan(geometry, spec, owned=owned.get("routes") or [], board_setup=setup, mcad=mcad, source={"path": path, "sha256": sha}, fence=fence)


REPOUR_MODES = ("none", "touched", "all")


def _repour_mode(repour: str | bool) -> str:
    mode = ("touched" if repour else "none") if isinstance(repour, bool) else repour
    if mode not in REPOUR_MODES:
        raise StitchError(f"repour must be one of {', '.join(REPOUR_MODES)} (got {repour!r})")
    return mode


def _guard_receipt(step: dict[str, Any]) -> dict[str, Any]:
    """Compact repour + DRC receipt of one guarded native write (pcb.routing.topology.apply / pcb.via_fence.apply)."""
    out: dict[str, Any] = {}
    r = step.get("repour")
    if r is not None:
        out["repour"] = {k: r.get(k) for k in ("mode", "repoured_count", "untouched_count") if r.get(k) is not None}
        if r.get("repoured"):
            out["repour"]["repoured"] = [row.get("name") for row in r["repoured"]]
        if r.get("skipped"):
            out["repour"]["skipped"] = r["skipped"]
        if isinstance(r.get("baseline"), dict):   # repoured DRC baseline: stale_pour_rows > 0 only with the opt-in
            out["repour"]["baseline"] = {k: r["baseline"].get(k) for k in ("violations_before", "violations_repoured", "stale_pour_rows",
                                                                          "repoured_count") if k in r["baseline"]}
    d = step.get("drc")
    if d is not None:
        out["drc"] = {k: d.get(k) for k in ("before", "after", "added_count", "removed_count", "allowed_new") if k in d}
    return out


def host_apply(bridge: Any, plan_value: dict[str, Any], *, repour: str | bool = "touched", drc: bool = True,
               allow_stale_pour_rows: bool = False) -> dict[str, Any]:
    """Apply a stitch plan through the guarded native writes. repour: touched (default; only the pours the added or
    removed vias overlap, on every layer for a through via), none, or all (whole board, the old behaviour). drc: the
    native DRC runs before and after each write; a write that adds DRC rows is rolled back byte-exactly and refused
    (ROUTING_DRC_REGRESSION / VIA_FENCE_DRC_REGRESSION). The grid and the fence are two writes: if the fence is
    refused after the grid went in, the grid write is compensated (its created vias re-read and removed by ownership
    index, the same pours repoured) and checked against the pre-apply board (DRC count + touched-scope IR hash); the apply fails
    either way, as "undone" or, when the check fails, as PARTIAL_APPLY with the remove hint (_compensate).
    allow_stale_pour_rows: with drc and a repour the grid write first repours the pours it will touch as its DRC
    baseline; rows that baseline adds (stale pours, poured under older rules) refuse the write natively
    (STALE_POUR_DRC_ROWS, rolled back) unless this is set. The receipt shows the baseline (repour.baseline)."""
    mode = _repour_mode(repour)
    guard = {"repour": mode, "drc": bool(drc)}
    stale = {"allow_stale_pour_rows": True} if allow_stale_pour_rows else {}   # routing writes only; sent only when set
    if plan_value.get("schema") != PLAN_SCHEMA or plan_hash(plan_value) != plan_value.get("plan_sha256"):
        raise StitchError("not an unmodified stitch plan (plan_sha256 does not match its content)")
    path, sha = plan_value["source"]["path"], plan_value["source"]["sha256"]
    current = _hash_of(bridge, path)
    if current != sha:
        raise StitchError(f"the PcbDoc changed since the plan (plan {sha[:12]}, now {current[:12]}): plan again")
    if plan_value["empty"]:
        return {"status": "noop", "path": path, "plan_sha256": plan_value["plan_sha256"], "output_sha256": current}
    out: dict[str, Any] = {"status": "applied", "path": path, "plan_sha256": plan_value["plan_sha256"], "counts": plan_value["counts"],
                           "guard": {**guard, **stale}}
    routed = False
    fence = plan_value.get("fence") or {}
    fence_pending = any(row.get("op") != "noop" for row in fence.get("changes") or [])
    grid_pending = bool(plan_value["changes"]["create"] or plan_value["changes"]["delete"])
    pre_geometry = _copper(bridge, path) if grid_pending and fence_pending else None   # compensation baseline
    if grid_pending:
        applied = _result(bridge.call("pcb.routing.topology.apply", {"path": path, "expected_sha256": sha, "managed_prefix": plan_value["managed_prefix"],
                                                                     "routes": plan_value["routes"], "reconnect": [], **guard, **stale}))
        out.update({"backup": applied.get("backup"), "routing_sha256": applied.get("output_sha256"),
                    "changes": {op: sum(1 for c in applied.get("changes") or [] if c.get("op") == op) for op in ("create", "replace", "delete", "noop")},
                    **_guard_receipt(applied)})
        sha = applied.get("output_sha256") or _hash_of(bridge, path)
        routed = True
    if fence_pending:
        try:
            fenced = _result(bridge.call("pcb.via_fence.apply", {"path": path, "expected_sha256": sha, "managed_prefix": fence["managed_prefix"],
                                                                 "generators": fence["generators"], **guard}))
        except Exception as exc:
            if not routed:
                raise
            raise _compensate(bridge, plan_value, applied, sha, pre_geometry, {**guard, **stale}, exc) from exc
        out["fence"] = {"status": fenced.get("status"), "backup": fenced.get("backup"),
                        "changes": {op: sum(1 for c in fenced.get("changes") or [] if c.get("op") == op) for op in ("create", "replace", "delete", "noop")},
                        **_guard_receipt(fenced)}
    out["output_sha256"] = _hash_of(bridge, path)
    return out


def _copper(bridge: Any, path: str) -> dict[str, Any]:
    from .etch_spatial import GEOMETRY_INCLUDE
    return _result(bridge.call("pcb.copper.inspect", {"path": path, "include": GEOMETRY_INCLUDE, "limit": 200000}))


SCOPE_KINDS = ("vias", "pads", "tracks", "arcs", "fills", "regions", "polygons")


def scope_layers(geometry: dict[str, Any], repour: dict[str, Any] | None) -> set[str]:
    """Copper layers of the pours a guarded write repoured (receipt names looked up in the geometry; all: every pour)."""
    repour = repour or {}
    names = {row.get("name") if isinstance(row, dict) else row for row in repour.get("repoured") or []}
    return {p.get("layer") for p in geometry.get("polygons") or [] if repour.get("mode") == "all" or p.get("name") in names} - {None}


# A pour row keeps only what the user defines (outline, net, layer, pour settings); its copper (pieces, areas, pour state
# flags, child counts) is generated by the repour and is not compared (fill = generated, H118).
POUR_KEYS = ("kind", "name", "layer", "net", "pour_index", "polygon_type", "hatch_style", "shelved", "outline")


def _pour_owned(row: dict[str, Any]) -> bool:
    """A track/arc/fill/region row that is copper of a pour (hatch strokes, poured regions): generated, not compared."""
    return row.get("skipped") == "polygon_owned" or row.get("owner") == "polygon" or row.get("in_polygon") is True


def scope_hash(geometry: dict[str, Any], layers: set[str]) -> str:
    """IR hash of the touched scope: every via plus the copper rows on `layers`, without native unique ids (a repour
    regenerates pour pieces under new ids). Pours are keyed by outline/net/layer/settings only; their fill is left out."""
    rows = []
    for kind in SCOPE_KINDS:
        for row in geometry.get(kind) or []:
            on = {row.get("layer")} | set(row.get("layers") or [])
            if kind != "vias" and not on & layers or kind != "polygons" and _pour_owned(row):
                continue
            kept = {k: v for k, v in row.items() if k in POUR_KEYS} if kind == "polygons" else \
                {k: v for k, v in row.items() if k not in ("unique_id", "native_id")}
            rows.append(json.dumps([kind, kept], sort_keys=True, separators=(",", ":")))
    return hashlib.sha256("\n".join(sorted(rows)).encode()).hexdigest()


def _native_error(error: Exception) -> dict[str, Any]:
    """Code, native code and message of a failed host job (ManagedBridgeError payload), not just str(error): the
    topology write wraps native refusals as PCB_ROUTING_TOPOLOGY_ROLLED_BACK and puts the real code in native_code."""
    payload = getattr(error, "payload", None)
    body = payload.get("error", payload) if isinstance(payload, dict) else None
    if not isinstance(body, dict):
        return {"code": None, "native_code": None, "message": str(error)}
    details = body.get("details") if isinstance(body.get("details"), dict) else {}
    out = {"code": body.get("code"), "native_code": details.get("native_code"), "message": body.get("message") or str(error)}
    native = details.get("native_details") if isinstance(details.get("native_details"), dict) else {}
    ids = native.get("unique_ids")
    if isinstance(ids, list):
        out["unique_id_count"] = len(ids)   # a count, not the list (a large grid names hundreds)
    return out


def _error_text(error: Exception) -> str:
    info = _native_error(error)
    codes = " / ".join(c for c in (info.get("native_code"), info.get("code")) if c)
    return f"{codes}: {info['message']}" if codes else info["message"]


def _compensate(bridge: Any, plan_value: dict[str, Any], applied: dict[str, Any], sha: str, pre: dict[str, Any] | None,
                guard: dict[str, Any], refusal: Exception) -> StitchError:
    """The fence write was refused after the grid write went in (the fence rollback left the grid state, `sha`). Undo
    the grid: re-read the vias the prefix owns now (pcb.routing.topology.inspect), check that every via the grid write
    created is there exactly once under its ownership index and nothing else is owned, then remove exactly those through
    the same guarded desired-state write (routes = the plan's kept routes, so the native write deletes the created
    ownership indexes; repour of the touched pours, DRC gate), then compare DRC count and touched-scope IR hash with the
    pre-apply board. Native unique ids are not used: AD26 does not persist the unique ids of vias/tracks/arcs, so the ids
    the create rows recorded are gone after the grid write's save/reopen (D3; STITCH5 proof c, 311 ids not owned).
    Returns the error to raise: undone, or PARTIAL_APPLY with the remove hint and the native error codes."""
    path, prefix = plan_value["source"]["path"], plan_value["managed_prefix"]
    rows = applied.get("changes") or []
    created = {row.get("id"): row.get("ownership_index") for row in rows if row.get("op") == "create"}
    kept = {row.get("ownership_index") for row in rows if row.get("op") == "noop"}
    refused = _native_error(refusal)
    detail: dict[str, Any] = {"fence_refusal": refused, "grid_backup": applied.get("backup"),
                              "removed_ownership_indexes": sorted(i for i in created.values() if isinstance(i, int))}

    def partial(reason: str) -> StitchError:
        error = StitchError(f"PARTIAL_APPLY: the fence write was refused ({_error_text(refusal)}) after the grid ({prefix}) went in, and the "
                            f"grid could not be undone: {reason}. The board has the grid without the fence (grid backup "
                            f"{applied.get('backup')}); remove it with: etch pcb stitch remove {path} --net {plan_value['spec']['net']} --prefix {prefix}")
        error.detail = {"status": "partial_apply", "reason": reason, **detail}  # type: ignore[attr-defined]
        return error

    if pre is None:
        return partial("no pre-apply geometry was read")
    if any(row.get("op") in ("replace", "delete", "migrate") for row in rows):
        return partial("the grid write also replaced or deleted existing vias, which a removal cannot restore")
    if not created or not all(created) or not all(isinstance(i, int) for i in created.values()) or None in kept:
        return partial("the grid write did not report the route id and ownership index of every row")
    try:
        owned = _result(bridge.call("pcb.routing.topology.inspect", {"path": path, "managed_prefix": prefix}))
    except Exception as error:
        detail["reread_error"] = _native_error(error)
        return partial(f"the owned vias could not be re-read before the removal ({_error_text(error)})")
    counts: dict[Any, int] = {}
    for route in owned.get("routes") or []:
        counts[route.get("ownership_index")] = counts.get(route.get("ownership_index"), 0) + 1
    want = set(created.values())
    missing = sorted(i for i in want if counts.get(i, 0) == 0)
    ambiguous = sorted(i for i in want | kept if counts.get(i, 0) > 1)
    foreign = sorted((i for i in counts if i not in want and i not in kept), key=str)
    detail["reread"] = {"owned": sum(counts.values()), "created": len(want), "missing": len(missing), "ambiguous": len(ambiguous), "unexpected": len(foreign)}
    if missing or ambiguous or foreign:
        return partial(f"the re-read before the removal does not match the grid write ({len(missing)} of {len(want)} created vias "
                       f"missing, {len(ambiguous)} ownership indexes ambiguous, {len(foreign)} unexpected owned under {prefix})")
    routes = [route for route in plan_value["routes"] if route.get("id") not in created]
    try:
        undone = _result(bridge.call("pcb.routing.topology.apply", {"path": path, "expected_sha256": sha, "managed_prefix": prefix, "routes": routes,
                                                                    "reconnect": [], **guard}))
    except Exception as error:   # the native write rolled itself back: the board is still at the grid state
        detail["removal_error"] = _native_error(error)
        return partial(f"the removal write was refused ({_error_text(error)})")
    deleted = {row.get("ownership_index") for row in undone.get("changes") or [] if row.get("op") == "delete"}
    other = sorted({str(row.get("op")) for row in undone.get("changes") or []} - {"delete", "noop"})
    post = _copper(bridge, path)
    layers = scope_layers(pre, applied.get("repour")) | scope_layers(post, undone.get("repour"))
    before, after = scope_hash(pre, layers), scope_hash(post, layers)
    drc_before, drc_after = (applied.get("drc") or {}).get("before"), (undone.get("drc") or {}).get("after")
    detail.update({"scope_layers": sorted(layers), "scope_sha256": {"pre_apply": before, "after_undo": after},
                   "drc": {"pre_apply": drc_before, "after_undo": drc_after} if guard.get("drc") else "off", **{"undo_" + k: v for k, v in _guard_receipt(undone).items()}})
    mismatch = []
    if deleted != want or other:
        mismatch.append(f"the removal deleted {len(deleted)} vias for {len(want)} created" + (f" and also wrote {', '.join(other)} rows" if other else ""))
    if before != after:
        mismatch.append("the touched-scope IR hash differs from the pre-apply board")
    if guard.get("drc") and (not isinstance(drc_before, int) or not isinstance(drc_after, int) or drc_after > drc_before):
        mismatch.append(f"the DRC count is higher than (or not comparable with) the pre-apply board ({drc_before} -> {drc_after})")
    if mismatch:
        return partial(f"after removing the {len(want)} grid vias {' and '.join(mismatch)}")
    error = StitchError(f"the fence write was refused ({_error_text(refusal)}); the grid write was undone ({len(want)} vias re-read and removed by "
                        f"ownership index, touched pours repoured): touched-scope IR hash equals the pre-apply board{' and DRC count ' + str(drc_after) + ' is not higher' if guard.get('drc') else ''}. "
                        f"Nothing is applied; fix the fence spec and plan again")
    error.detail = {"status": "undone", **detail}  # type: ignore[attr-defined]
    return error


def removal_spec(net: str, prefix: str, via: dict[str, Any] | None = None) -> dict[str, Any]:
    return {"net": net, "prefix": prefix, "present": False, "via": via or {"diameter_mm": 0.6, "hole_mm": 0.3}, "clearance_mm": 0.2}


def load_spec(path: str) -> dict[str, Any]:
    text = Path(path).expanduser().read_text(encoding="utf-8")
    if path.lower().endswith((".yaml", ".yml")):
        import yaml  # optional dependency, like the islands rules files
        return yaml.safe_load(text)
    return json.loads(text)


def summary_lines(value: dict[str, Any]) -> list[str]:
    counts = value.get("counts") or {}
    lines = [f"{value.get('managed_prefix')}: {counts.get('desired', 0)} vias ({counts.get('grid', 0)} grid, {counts.get('shield', 0)} shield) "
             f"on {', '.join(value.get('layers') or [])}; owned now {counts.get('owned', 0)}: "
             f"+{counts.get('create', 0)} -{counts.get('delete', 0)} ={counts.get('keep', 0)}"]
    fence = value.get("fence") or {}
    if fence.get("changes"):
        ops = [row.get("op") for row in fence["changes"]]
        lines.append(f"{fence['managed_prefix']} (pcb.via_fence): " + ", ".join(f"{op} {ops.count(op)}" for op in sorted(set(ops))))
    for warning in value.get("warnings") or []:
        lines.append("warning: " + warning)
    if value.get("skipped"):
        lines.append("skipped: " + ", ".join(f"{k} {v}" for k, v in value["skipped"].items()))
    lines.append("plan is empty" if value.get("empty") else f"plan {value.get('plan_sha256', '')[:16]} (apply with: etch pcb stitch apply --plan FILE)")
    return lines


def _cli_allow_stale(args: argparse.Namespace) -> bool:
    return bool(getattr(args, "allow_stale_pour_rows", False))


def _cli_repour(args: argparse.Namespace) -> str:
    return "none" if getattr(args, "no_repour", False) else "all" if getattr(args, "repour_all", False) else "touched"


def run(args: argparse.Namespace, bridge_factory: Callable[[], Any]) -> int:
    """etch pcb stitch plan|apply|remove."""
    if args.stitch_mode == "plan":
        if not args.pcb or not args.spec:
            raise StitchError("etch pcb stitch plan needs the PcbDoc host path and --spec")
        value = host_plan(bridge_factory(), args.pcb, load_spec(args.spec))
    elif args.stitch_mode == "remove":
        if not args.pcb or not args.net:
            raise StitchError("etch pcb stitch remove needs the PcbDoc host path and --net (and --prefix unless it is stitch-<net>)")
        value = host_plan(bridge_factory(), args.pcb, removal_spec(args.net, args.prefix or f"stitch-{args.net.lower()}"))
        value = host_apply(bridge_factory(), value, repour=_cli_repour(args), drc=not getattr(args, "no_drc", False),
                           allow_stale_pour_rows=_cli_allow_stale(args)) if not args.dry_run else value
    else:
        if not args.plan:
            raise StitchError("etch pcb stitch apply needs --plan (the file etch pcb stitch plan wrote)")
        value = host_apply(bridge_factory(), json.loads(Path(args.plan).expanduser().read_text(encoding="utf-8")), repour=_cli_repour(args),
                           drc=not getattr(args, "no_drc", False), allow_stale_pour_rows=_cli_allow_stale(args))
    if getattr(args, "out", None):
        Path(args.out).expanduser().write_text(json.dumps(value, indent=1) + "\n", encoding="utf-8")
    if args.json or value.get("schema") != PLAN_SCHEMA:
        print(json.dumps({k: v for k, v in value.items() if k not in ("routes",)} if not args.json else value, indent=1))
    else:
        print("\n".join(summary_lines(value)))
    return 0
