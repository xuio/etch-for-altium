"""Spatial copper queries (`etch pcb under|gaps|net|clearance|distance|pair|reference`) over ONE saved geometry.

Geometry = a `pcb.copper.inspect` result (schema org.etch.pcb-copper >= 1.5.0) with pads, vias, polygons, regions, fills,
tracks, arcs and components. It is fetched once from the host (read-only) and cached on the client keyed by the PcbDoc's
SHA-256 (`load_geometry` is the only seam; a saved result JSON needs no host). Every query then runs here, in pure Python.

Model: every copper object is a set of "strokes" (segment + half-width; a disc is a zero-length stroke) plus, for areas
(pour pieces, copper regions/fills, rectangular pads), filled rings with holes. Edge-to-edge distance between two objects =
min stroke-to-stroke distance minus both half-widths, 0 when a stroke end lies inside the other's filled area. Arcs are
chords with sagitta <= ARC_SAGITTA_MM (stated). Rounded-rectangular/octagonal pads are their bounding box (distances are
lower bounds by at most the corner cut). Plane layers (negative) are never treated as copper: queries that touch one say so.

Principle (as `etch pcb copper-at`): never a confident wrong answer. When the input could hide copper (missing kinds, filters,
truncation, hatched pours, unreadable rows, plane layers) the result carries `indeterminate_reasons`.
"""
from __future__ import annotations

import fnmatch
import hashlib
import heapq
import json
import math
from pathlib import Path
from typing import Any, Callable, Iterable

from . import etch_lengths
from .etch_copper_at import HIDING_FIELDS, inside_piece, load_result, pad_geometry

GEOMETRY_INCLUDE = ["pads", "vias", "outline", "polygons", "regions", "fills", "tracks", "arcs", "components"]
MIN_VERSION = (1, 5, 0)
ARC_SAGITTA_MM = 0.005
CELL_MM = 1.0
SAMPLE_STEP_MM = 0.05
STADIUM_SEGMENTS = 24
AREA_KINDS = ("polygons", "regions", "fills")
QUERY_KINDS = ("pads", "vias", "tracks", "arcs", "polygons", "regions", "fills")
NEAR_KINDS = {"track", "arc", "pad", "via", "pour", "region", "fill"}
EXIT_INDETERMINATE = 3  # CLI exit code: result printed but indeterminate (or geometry truncated)


class SpatialError(ValueError):
    pass


# ----------------------------------------------------------------------------------------------- geometry load seam

def geometry_cache_key(file_sha256: str, build_id: str | None) -> str:
    return hashlib.sha256(f"org.etch.pcb-copper>=1.5.0\0{','.join(GEOMETRY_INCLUDE)}\0{file_sha256}\0{build_id or ''}".encode()).hexdigest()


def fetch_geometry(bridge: Any, native_path: str) -> dict[str, Any]:
    """One read-only host job: the whole board's copper geometry."""
    value = bridge.call("pcb.copper.inspect", {"path": native_path, "include": GEOMETRY_INCLUDE, "limit": 200000})
    return value.get("result", value) if isinstance(value, dict) else value


def load_geometry(source: str, *, bridge_factory: Callable[[], Any] | None = None, no_cache: bool = False,
                  log: Callable[[str], None] = lambda _m: None) -> tuple[dict[str, Any], dict[str, Any]]:
    """(geometry result, provenance). source = saved result .json (no host), a host PcbDoc path or a local PcbDoc (staged).

    Cache: <etch state>/geometry/<key>.json, key = PcbDoc SHA-256 (host: hash probe, no download; local: file hash) +
    schema/include + host worker build. A changed file or plugin build never hits an old entry."""
    if source.lower().endswith(".json"):
        result = load_result(source)
        return check_geometry(result), {"source": "saved", "path": str(Path(source).expanduser())}
    if not source.lower().endswith(".pcbdoc"):
        raise SpatialError("geometry source must be a saved pcb.copper.inspect .json or a .PcbDoc")
    if bridge_factory is None:
        raise SpatialError("a .PcbDoc source needs the host")
    from . import etch_daily, etch_ops
    bridge = bridge_factory()
    settings = etch_daily.load_settings()
    stager = etch_daily.Stager(bridge, settings)
    if etch_daily.is_local_file(source):
        local = Path(source).expanduser().resolve()
        staged = stager.push_input(local, etch_daily.slot_path(settings, local), trust_manifest=True)
        native, digest = staged.native, staged.sha256
    else:
        native, digest = source, stager.remote_sha256(source)
        if digest is None:
            raise SpatialError(f"{source} not found on the host")
    try:
        build_id = etch_ops.host_build_id(bridge.health())
    except Exception:  # no build id: never serve a cached result from another plugin build
        build_id = None
    cache = settings.state_dir / "geometry" / f"{geometry_cache_key(digest, build_id)}.json" if build_id else None
    if cache is not None and cache.is_file() and not no_cache:
        log(f"etch: geometry cache hit {cache}")
        return check_geometry(json.loads(cache.read_text(encoding="utf-8"))), {"source": "cache", "path": str(cache), "pcbdoc": native, "sha256": digest}
    result = check_geometry(fetch_geometry(bridge, native))
    problems = provenance_problems(result, digest)
    if problems:
        result["etch_provenance_reasons"] = problems
        return result, {"source": "host", "path": None, "pcbdoc": native, "sha256": digest, "not_cached": problems}
    if cache is not None and not result.get("truncated"):
        cache.parent.mkdir(parents=True, exist_ok=True)
        cache.write_text(json.dumps(result), encoding="utf-8")
    return result, {"source": "host", "path": str(cache) if cache else None, "pcbdoc": native, "sha256": digest}


def _hex(digest: str | None) -> str:
    return (digest or "").lower().removeprefix("sha256:")


def provenance_problems(result: dict[str, Any], digest: str | None) -> list[str]:
    """Why a fetched geometry must not be trusted as the file `digest` (and must not be cached under it)."""
    problems = []
    if result.get("read_only_unchanged") is not True:
        problems.append(f"the PcbDoc was open with unsaved edits when fetched (read_only_unchanged={result.get('read_only_unchanged')!r}): "
                        "the geometry is the in-memory board, not the file; save or close it and refetch")
    if _hex(result.get("native_sha256")) != _hex(digest):
        problems.append(f"the file the host read (native_sha256 {result.get('native_sha256')}) is not the file hashed for the cache key (sha256:{_hex(digest)})")
    return problems


def check_geometry(result: dict[str, Any]) -> dict[str, Any]:
    if not isinstance(result, dict) or result.get("schema") != "org.etch.pcb-copper":
        raise SpatialError("not a pcb.copper.inspect result")
    try:
        version = tuple(int(p) for p in str(result.get("version") or "0").split("."))
    except ValueError:
        version = (0,)
    if version < MIN_VERSION:
        raise SpatialError(f"pcb.copper.inspect {result.get('version')} has no tracks/arcs/components; need >= 1.5.0 (host plugin update)")
    return result


# ----------------------------------------------------------------------------------------------- primitives

def _seg_point(px: float, py: float, ax: float, ay: float, bx: float, by: float) -> tuple[float, float, float]:
    dx, dy = bx - ax, by - ay
    length2 = dx * dx + dy * dy
    t = 0.0 if length2 == 0 else max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / length2))
    cx, cy = ax + t * dx, ay + t * dy
    return math.hypot(px - cx, py - cy), cx, cy


def _segments_cross(a: tuple, b: tuple) -> bool:
    def orient(p, q, r):
        return (q[0] - p[0]) * (r[1] - p[1]) - (q[1] - p[1]) * (r[0] - p[0])
    p1, p2, p3, p4 = (a[0], a[1]), (a[2], a[3]), (b[0], b[1]), (b[2], b[3])
    d1, d2, d3, d4 = orient(p3, p4, p1), orient(p3, p4, p2), orient(p1, p2, p3), orient(p1, p2, p4)
    return ((d1 > 0) != (d2 > 0)) and ((d3 > 0) != (d4 > 0)) and d1 != 0 and d2 != 0 and d3 != 0 and d4 != 0


def seg_seg(a: tuple, b: tuple) -> tuple[float, tuple[float, float]]:
    """Centre-line distance of two segments (x1, y1, x2, y2) and the midpoint of the closest pair."""
    if _segments_cross(a, b):
        # intersection point
        x1, y1, x2, y2 = a
        x3, y3, x4, y4 = b
        den = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4)
        t = ((x1 - x3) * (y3 - y4) - (y1 - y3) * (x3 - x4)) / den
        return 0.0, (x1 + t * (x2 - x1), y1 + t * (y2 - y1))
    best = (math.inf, (0.0, 0.0))
    for (px, py), (ax, ay, bx, by) in (((a[0], a[1]), b), ((a[2], a[3]), b), ((b[0], b[1]), a), ((b[2], b[3]), a)):
        d, cx, cy = _seg_point(px, py, ax, ay, bx, by)
        if d < best[0]:
            best = (d, ((px + cx) / 2, (py + cy) / 2))
    return best


class Item:
    """One copper object on one layer: strokes (x1, y1, x2, y2, half) and optional filled rings (contour dicts)."""
    __slots__ = ("kind", "net", "layer", "ref", "strokes", "fill", "length", "width", "bbox", "copper", "join", "approx")

    def __init__(self, kind: str, net: str | None, layer: str, ref: str, strokes: list[tuple], fill: list[dict] | None = None,
                 length: float = 0.0, width: float | None = None):
        self.kind, self.net, self.layer, self.ref, self.strokes, self.fill = kind, net, layer, ref, strokes, fill
        self.length, self.width, self.copper = length, width, True
        # join = identity shared by the per-layer copies of one via/through pad (unique id or exact x/y; never a placeholder)
        # approx = why the outline is only bracketed (custom/rounded pads modelled by their box), None when exact
        self.join: tuple | None = None
        self.approx: tuple[bool, str] | None = None  # (decides -> indeterminate, text)
        xs = [v for s in strokes for v in (s[0] - s[4], s[2] - s[4], s[0] + s[4], s[2] + s[4])]
        ys = [v for s in strokes for v in (s[1] - s[4], s[3] - s[4], s[1] + s[4], s[3] + s[4])]
        self.bbox = (min(xs), min(ys), max(xs), max(ys)) if xs else (0.0, 0.0, 0.0, 0.0)

    def label(self) -> str:
        if self.kind in ("track", "arc") and (not self.ref or self.ref == "?"):
            s0, s1 = self.strokes[0], self.strokes[-1]
            return f"{self.kind} ({s0[0]:.2f},{s0[1]:.2f})-({s1[2]:.2f},{s1[3]:.2f})"
        if self.kind == "via" and (not self.ref or self.ref == "?"):
            return f"via ({self.strokes[0][0]:.2f},{self.strokes[0][1]:.2f})"
        return f"{self.kind} {self.ref}"


def _box_ring(cx: float, cy: float, sx: float, sy: float, rotation: float) -> list[list[float]]:
    angle = math.radians(rotation or 0.0)
    c, s = math.cos(angle), math.sin(angle)
    return [[cx + dx * c - dy * s, cy + dx * s + dy * c] for dx, dy in ((-sx / 2, -sy / 2), (sx / 2, -sy / 2), (sx / 2, sy / 2), (-sx / 2, sy / 2))]


def _ring_strokes(ring: list[list[float]]) -> list[tuple]:
    return [(ring[i][0], ring[i][1], ring[(i + 1) % len(ring)][0], ring[(i + 1) % len(ring)][1], 0.0) for i in range(len(ring))]


def arc_chords(cx: float, cy: float, r: float, a1: float, a2: float) -> list[tuple[float, float]]:
    sweep = ((a2 - a1) % 360 + 360) % 360 or 360.0
    if r <= ARC_SAGITTA_MM:
        steps = 4
    else:
        step = 2 * math.degrees(math.acos(max(-1.0, 1 - ARC_SAGITTA_MM / r)))
        steps = max(2, math.ceil(sweep / max(step, 0.5)))
    return [(cx + r * math.cos(math.radians(a1 + sweep * i / steps)), cy + r * math.sin(math.radians(a1 + sweep * i / steps))) for i in range(steps + 1)]


def pad_item(pad: dict[str, Any], layer: str) -> Item | None:
    geometry = pad_geometry(pad, layer)
    if geometry.get("size_mm") is None or pad.get("x_mm") is None:
        return None
    sx, sy = geometry["size_mm"]
    rotation = pad.get("rotation_deg") or 0.0
    ox, oy = geometry["offset_mm"]
    angle = math.radians(rotation)
    cx = pad["x_mm"] + ox * math.cos(angle) - oy * math.sin(angle)
    cy = pad["y_mm"] + ox * math.sin(angle) + oy * math.cos(angle)
    ref = f"{pad.get('designator')}.{pad.get('pin')}"
    shape = geometry.get("shape")
    if shape in ("round", "rounded"):
        long_, short = max(sx, sy), min(sx, sy)
        a = (long_ - short) / 2
        ux, uy = (math.cos(angle), math.sin(angle)) if sx >= sy else (-math.sin(angle), math.cos(angle))
        item = Item("pad", pad.get("net"), layer, ref, [(cx - a * ux, cy - a * uy, cx + a * ux, cy + a * uy, short / 2)])
    else:
        ring = _box_ring(cx, cy, sx, sy, rotation)
        item = Item("pad", pad.get("net"), layer, ref, _ring_strokes(ring), [{"hole": False, "points_mm": ring}])
        if shape in ("rounded-rectangular", "octagonal"):
            item.approx = (False, f"pad {ref} ({shape}) is modelled by its box: a gap decided by it is a lower bound (corner rounding not modelled)")
        elif shape != "rectangular":
            item.approx = (True, f"pad {ref} has shape {shape!r}, modelled by its bounding box: the minimum it decides is only a lower bound")
    item.join = ("pad", pad["unique_id"]) if pad.get("unique_id") else ("pad", pad.get("designator"), pad.get("pin"), pad["x_mm"], pad["y_mm"])
    return item


def via_join(via: dict[str, Any]) -> tuple:
    uid = via.get("unique_id")
    return ("via", uid) if uid and uid != "?" else ("via", via["x_mm"], via["y_mm"])


class Board:
    """Copper items per layer with a uniform grid index (CELL_MM) over stroke bounding boxes."""

    def __init__(self, result: dict[str, Any]):
        self.result = result
        self.stack = [entry.get("name") for entry in result.get("layer_stack") or []]
        self.kinds = {(entry.get("name") or ""): entry.get("kind") for entry in result.get("layer_stack") or []}
        self.items: dict[str, list[Item]] = {name: [] for name in self.stack}
        self.unmodelled: list[str] = []
        self.pads = result.get("pads") or []
        for pad in self.pads:
            for layer in pad.get("layers") or []:
                item = pad_item(pad, layer)
                if item is None:
                    self.unmodelled.append(f"pad {pad.get('designator')}.{pad.get('pin')} on {layer}: no position/size")
                    continue
                if pad_geometry(pad, layer).get("shape") not in {"rectangular", "rounded", "round", "rounded-rectangular", "octagonal"}:
                    self.unmodelled.append(f"pad {pad.get('designator')}.{pad.get('pin')} on {layer}: shape {pad_geometry(pad, layer).get('shape')!r} taken as its bounding box")
                self._add(item)
        for via in result.get("vias") or []:
            if via.get("x_mm") is None or via.get("diameter_mm") is None:
                self.unmodelled.append(f"via {via.get('unique_id')}: no position/diameter")
                continue
            for layer in via.get("layers") or []:
                item = Item("via", via.get("net"), layer, via.get("unique_id") or "?", [(via["x_mm"], via["y_mm"], via["x_mm"], via["y_mm"], via["diameter_mm"] / 2)])
                item.join = via_join(via)
                self._add(item)
        for track in result.get("tracks") or []:
            if not track.get("copper") or track.get("length_mm") is None or track.get("width_mm") is None:
                continue
            (x1, y1), (x2, y2) = track["start_mm"], track["end_mm"]
            self._add(Item("track", track.get("net"), track["layer"], track.get("unique_id") or "?", [(x1, y1, x2, y2, track["width_mm"] / 2)],
                           length=track["length_mm"], width=track["width_mm"]))
        for arc in result.get("arcs") or []:
            if not arc.get("copper") or arc.get("length_mm") is None or arc.get("width_mm") is None:
                continue
            points = arc_chords(arc["center_mm"][0], arc["center_mm"][1], arc["radius_mm"], arc["start_deg"], arc["end_deg"])
            strokes = [(points[i][0], points[i][1], points[i + 1][0], points[i + 1][1], arc["width_mm"] / 2) for i in range(len(points) - 1)]
            self._add(Item("arc", arc.get("net"), arc["layer"], arc.get("unique_id") or "?", strokes, length=arc["length_mm"], width=arc["width_mm"]))
        for polygon in result.get("polygons") or []:
            for index, piece in enumerate(polygon.get("pieces") or []):
                contours = piece.get("contours") or []
                strokes = [s for contour in contours for s in _ring_strokes(contour.get("points_mm") or []) if len(contour.get("points_mm") or []) >= 3]
                if strokes:
                    self._add(Item("pour", polygon.get("net"), polygon.get("layer"), f"{polygon.get('name')}#{index}", strokes, contours))
        for kind in ("regions", "fills"):
            for row in result.get(kind) or []:
                if not row.get("copper"):
                    continue
                contours = row.get("contours") or []
                strokes = [s for contour in contours for s in _ring_strokes(contour.get("points_mm") or []) if len(contour.get("points_mm") or []) >= 3]
                if strokes:
                    self._add(Item(row.get("kind") or kind[:-1], row.get("net"), row.get("layer"), row.get("unique_id") or "?", strokes, contours))
        self.grid: dict[str, dict[tuple[int, int], list[tuple[Item, int]]]] = {}
        # filled items per layer: an outline-edge grid never finds an area that CONTAINS the query box, so they are tested by bbox
        self.filled: dict[str, list[Item]] = {layer: [i for i in items if i.fill] for layer, items in self.items.items()}
        for layer, items in self.items.items():
            cells: dict[tuple[int, int], list[tuple[Item, int]]] = {}
            for item in items:
                for index, stroke in enumerate(item.strokes):
                    for cell in _cells(_stroke_box(stroke)):
                        cells.setdefault(cell, []).append((item, index))
            self.grid[layer] = cells

    def _add(self, item: Item) -> None:
        if item.layer not in self.items:
            self.items[item.layer] = []
            self.unmodelled.append(f"{item.label()} on {item.layer!r}: layer not in layer_stack")
        self.items[item.layer].append(item)

    def layer(self, name: str) -> str:
        for candidate in self.stack:
            if candidate.lower() == name.lower():
                return candidate
        aliases = {f"l{i + 1}": n for i, n in enumerate(self.stack)}
        if name.lower() in aliases:
            return aliases[name.lower()]
        raise SpatialError(f"layer {name!r} not in layer_stack {self.stack} (L1..L{len(self.stack)} also accepted)")

    def nets(self) -> set[str]:
        return {item.net for items in self.items.values() for item in items if item.net}

    def near_strokes(self, layer: str, box: tuple[float, float, float, float]) -> Iterable[tuple[Item, int]]:
        seen: set[tuple[int, int]] = set()
        cells = self.grid.get(layer) or {}
        for cell in _cells(box):
            for item, index in cells.get(cell, ()):
                key = (id(item), index)
                if key not in seen:
                    seen.add(key)
                    yield item, index


def _boxes_touch(a: tuple, b: tuple) -> bool:
    return a[0] <= b[2] and b[0] <= a[2] and a[1] <= b[3] and b[1] <= a[3]


def near_items(board: "Board", layer: str, box: tuple[float, float, float, float]) -> list[Item]:
    """Every item on `layer` that may touch `box`: outline strokes from the grid + filled areas whose bbox meets the box
    (a pour/region/fill/pad containing the whole box has no edge near it)."""
    seen: set[int] = set()
    out: list[Item] = []
    for item, _ in board.near_strokes(layer, box):
        if id(item) not in seen:
            seen.add(id(item))
            out.append(item)
    for item in board.filled.get(layer) or []:
        if id(item) not in seen and _boxes_touch(item.bbox, box):
            seen.add(id(item))
            out.append(item)
    return out


def _stroke_box(stroke: tuple) -> tuple[float, float, float, float]:
    x1, y1, x2, y2, half = stroke
    return (min(x1, x2) - half, min(y1, y2) - half, max(x1, x2) + half, max(y1, y2) + half)


def _cells(box: tuple[float, float, float, float]) -> Iterable[tuple[int, int]]:
    for i in range(math.floor(box[0] / CELL_MM), math.floor(box[2] / CELL_MM) + 1):
        for j in range(math.floor(box[1] / CELL_MM), math.floor(box[3] / CELL_MM) + 1):
            yield i, j


def stroke_gap(a: tuple, b: tuple) -> tuple[float, tuple[float, float]]:
    d, point = seg_seg(a[:4], b[:4])
    return max(0.0, d - a[4] - b[4]), point


def _inside_fill(item: Item, x: float, y: float) -> bool:
    return bool(item.fill) and item.bbox[0] <= x <= item.bbox[2] and item.bbox[1] <= y <= item.bbox[3] and inside_piece((x, y), item.fill)


def item_gap(a: Item, b: Item) -> tuple[float, tuple[float, float]]:
    """Edge-to-edge copper distance of two items on one layer (0 = touching/overlapping) and where."""
    for source, target in ((a, b), (b, a)):
        if target.fill:
            for stroke in source.strokes:
                if _inside_fill(target, stroke[0], stroke[1]):
                    return 0.0, (stroke[0], stroke[1])
    best = (math.inf, (0.0, 0.0))
    for sa in a.strokes:
        for sb in b.strokes:
            value = stroke_gap(sa, sb)
            if value[0] < best[0]:
                best = value
    return best


# ----------------------------------------------------------------------------------------------- input checks

def input_reasons(result: dict[str, Any], layers: Iterable[str], kinds: Iterable[str] = QUERY_KINDS) -> tuple[list[str], list[str]]:
    """Why the geometry could hide copper on `layers` (indeterminate) + plain warnings."""
    reasons: list[str] = list(result.get("etch_provenance_reasons") or [])
    warnings: list[str] = []
    layers = list(layers)
    if "read_only_unchanged" in result and result["read_only_unchanged"] is not True:
        reasons.append(f"the PcbDoc was open with unsaved edits when fetched (read_only_unchanged={result['read_only_unchanged']!r}): "
                       "the geometry is the in-memory board, not the file; save or close it and refetch")
    filt = result.get("filter") or {}
    include = filt.get("include") or []
    for kind in kinds:
        if kind not in include:
            reasons.append(f"geometry does not include {kind}: that copper is not seen")
    truncated = [k for k in result.get("truncated_kinds") or [] if k in kinds or k == "components"]
    if truncated:
        reasons.append(f"geometry is truncated for {truncated}: copper may be missing (raise limit)")
    for key in ("nets", "designators", "region_mm", "layers"):
        if filt.get(key):
            reasons.append(f"geometry was fetched with a {key} filter ({filt[key]}): copper outside it is not seen; fetch the whole board")
    kinds_by_layer = {(e.get("name") or ""): e.get("kind") for e in result.get("layer_stack") or []}
    for layer in layers:
        if kinds_by_layer.get(layer) == "plane":
            reasons.append(f"{layer} is a plane layer (negative): its copper is everything not voided, which this geometry does not describe")
    counts = result.get("counts") or {}
    for kind in ("regions", "fills", "tracks", "arcs"):
        lost = (counts.get(f"{kind}_skipped") or {}).get("layer_unavailable")
        if lost:
            reasons.append(f"{lost} {kind} have an unreadable layer and were not returned")
    hiding = sorted(key for key, value in (result.get("unavailable_fields") or {}).items()
                    if value and "." in key and key.split(".")[0] in (*AREA_KINDS, "tracks", "arcs", "pads", "vias")
                    and key.split(".", 1)[1] in HIDING_FIELDS | {"start", "end", "width", "center", "radius", "start_angle", "end_angle", "x", "y", "diameter", "size_on_layer"})
    if hiding:
        reasons.append(f"copper rows with unreadable layer/net/geometry: {hiding}")
    if (result.get("simplification") or {}).get("topology_violations"):
        reasons.append("contour simplification broke hole topology; refetch without simplify_mm/max_contour_points")
    elif (result.get("simplification") or {}).get("applied"):
        warnings.append("pour contours were simplified (see simplification): distances to pours are approximate")
    lowered = {name.lower() for name in layers}
    for polygon in result.get("polygons") or []:
        if (polygon.get("layer") or "").lower() not in lowered:
            continue
        strokes = sum(int((polygon.get("child_counts") or {}).get(k) or 0) for k in ("tracks", "arcs"))
        if strokes:
            reasons.append(f"polygon {polygon.get('name')} ({polygon.get('net')} on {polygon.get('layer')}) is hatched: its {strokes} strokes are not in the contours")
        if polygon.get("pour_state") not in ("poured", "shelved"):
            warnings.append(f"polygon {polygon.get('name')} on {polygon.get('layer')} is {polygon.get('pour_state')}: copper as last poured")
    return list(dict.fromkeys(reasons)), list(dict.fromkeys(warnings))


def _envelope(result: dict[str, Any], query: dict[str, Any], layers: list[str], method: str, board: Board,
              extra_reasons: list[str] | None = None, kinds: Iterable[str] = QUERY_KINDS) -> dict[str, Any]:
    reasons, warnings = input_reasons(result, layers, kinds)
    reasons += extra_reasons or []
    if board.unmodelled:
        warnings.append(f"{len(board.unmodelled)} object(s) modelled approximately or skipped: {board.unmodelled[:5]}")
    return {"query": query, "units": "mm", "frame": result.get("frame"), "layers_considered": layers,
            "status": "indeterminate" if reasons else "complete", "indeterminate_reasons": reasons,
            "warnings": warnings, "method": method, "source_sha256": result.get("native_sha256"), "source_path": result.get("path")}


def _r(value: float | None, digits: int = 3) -> float | None:
    return None if value is None or value == math.inf else round(value, digits)


def _match_nets(board: Board, spec: str) -> set[str]:
    """Comma list of net names or globs; '@ground' = ground-named nets (etch islands' ground_class), '@supply' = supply-named."""
    from .etch_islands import ground_class
    nets = board.nets()
    chosen: set[str] = set()
    for token in (t.strip() for t in spec.split(",")):
        if not token:
            continue
        if token == "@ground":
            chosen |= {n for n in nets if ground_class(n)}
        elif token == "@supply":
            chosen |= {n for n in nets if _supply(n)}
        else:
            chosen |= {n for n in nets if fnmatch.fnmatchcase(n.upper(), token.upper())}
    if not chosen:
        raise SpatialError(f"no net on the board matches {spec!r}")
    return chosen


SELECTOR_KINDS = ("island", "class")
NETS_SHOWN = 12  # clearance echoes at most this many names per side (+ the count)


class Design:
    """The design export behind island:/class: selectors, the island settings, and where it came from."""

    def __init__(self, document: dict[str, Any], *, source: str, pcb_sha256: set[str] | None = None,
                 r_bridge: float | None = None, rules: list[tuple[str, str]] | None = None, rules_label: str | None = None,
                 warnings: list[str] | None = None):
        self.document, self.source, self.pcb_sha256 = document, source, pcb_sha256
        self.r_bridge, self.rules, self.rules_label = r_bridge, list(rules or []), rules_label
        self.warnings = list(warnings or [])
        self._report: dict[str, Any] | None = None

    def islands(self) -> dict[str, Any]:
        if self._report is None:
            from . import etch_islands
            self._report = etch_islands.analyse(self.document, r_bridge=self.r_bridge or etch_islands.DEFAULT_R_BRIDGE,
                                                rules=self.rules)
        return self._report

    def settings(self) -> dict[str, Any]:
        from . import etch_islands
        return {"r_bridge_ohm": self.r_bridge or etch_islands.DEFAULT_R_BRIDGE, "rules": self.rules_label or
                (f"{len(self.rules)} inline rule(s)" if self.rules else "none"), "design": self.source}


def _as_design(design: "Design | dict[str, Any] | None") -> "Design | None":
    return Design(design, source="document") if isinstance(design, dict) else design


def resolve_selectors(spec: str, design: "Design | dict[str, Any] | None") -> tuple[str, set[str], list[dict[str, Any]]]:
    """Split a comma net list into (plain tokens for name/glob matching, exact net names from ``island:<id|name|member
    net>`` (an ``etch islands`` island of the design export, with the design's --rules/--r-bridge) and ``class:<glob>``
    (PCB net classes of the export), selector info). Expanded names are matched exactly (never as globs)."""
    tokens = [t.strip() for t in spec.split(",") if t.strip()]
    if not any(t.partition(":")[0].lower() in SELECTOR_KINDS for t in tokens):
        return spec, set(), []
    design = _as_design(design)
    if design is None:
        raise SpatialError("island:/class: selectors need the design export: add --snapshot HANDLE (or ETCH_SNAPSHOT) "
                           "or --design EXPORT.json")
    plain: list[str] = []
    exact: set[str] = set()
    info: list[dict[str, Any]] = []
    for token in tokens:
        kind, _, name = token.partition(":")
        kind, name = kind.lower(), name.strip()
        if kind == "island":
            report = design.islands()
            islands = [i for i in report["islands"] if i["id"] == name or i["name"] == name]
            islands = islands or [i for i in report["islands"] if i["id"].lower() == name.lower() or i["name"].lower() == name.lower()]
            islands = islands or [i for i in report["islands"] if name in i["nets"]]
            if not islands:
                names = ", ".join(f"{i['id']} {i['name']}" for i in report["islands"] if i["significant"])
                raise SpatialError(f"{token}: no island with that id, name or member net (islands: {names})")
            if len(islands) > 1:
                raise SpatialError(f"{token} is ambiguous: islands " + ", ".join(f"{i['id']} {i['name']}" for i in islands)
                                   + " match; use the id")
            nets = set(islands[0]["nets"])
            info.append({"selector": token, "island": islands[0]["id"], "island_name": islands[0]["name"], "nets": len(nets),
                         "island_settings": design.settings()})
        elif kind == "class":
            classes = (design.document.get("classes") or {}).get("pcb") or []
            rows = [c for c in classes if int(c.get("kind") or 0) == 0
                    and fnmatch.fnmatchcase(str(c.get("name") or "").lower(), name.lower())]
            nets = {str(n) for c in rows for n in c.get("members") or []}
            if not nets:
                known = ", ".join(sorted(str(c.get("name")) for c in classes if int(c.get("kind") or 0) == 0))
                raise SpatialError(f"{token}: no PCB net class matches (net classes: {known or 'none'})")
            info.append({"selector": token, "classes": sorted(str(c.get("name")) for c in rows), "nets": len(nets)})
        else:
            plain.append(token)
            continue
        exact |= nets
    return ",".join(plain), exact, info


def _select(board: "Board", plain: str, exact: set[str], spec: str) -> set[str]:
    """Nets of a resolved spec: plain tokens by name/glob, selector-expanded names exactly (case-sensitive)."""
    nets = _match_nets(board, plain) if plain else set()
    nets |= exact & board.nets()
    if not nets:
        raise SpatialError(f"no net on the board matches {spec!r}")
    return nets


def _echo_spec(spec: str, limit: int = 120) -> str:
    """A pasted list of 100+ names is not echoed back in full."""
    if len(spec) <= limit:
        return spec
    count = len([t for t in spec.split(",") if t.strip()])
    return spec[:limit].rsplit(",", 1)[0] + f",... ({count} names)"


def _supply(net: str) -> bool:
    upper = net.upper().lstrip("+")
    return upper.startswith(("VCC", "VDD", "VIN", "VBUS", "VBAT", "VSYS", "VREF", "PWR", "AVDD", "DVDD")) or \
        bool(__import__("re").match(r"^\+?\d+V\d*|^V\d|^\d+V", net.upper()))


# ----------------------------------------------------------------------------------------------- 1. under

def _clip_length(stroke: tuple, box: tuple[float, float, float, float]) -> float:
    """Length of the centre line inside an axis-aligned box (Liang-Barsky)."""
    x1, y1, x2, y2 = stroke[:4]
    dx, dy = x2 - x1, y2 - y1
    t0, t1 = 0.0, 1.0
    for p, q in ((-dx, x1 - box[0]), (dx, box[2] - x1), (-dy, y1 - box[1]), (dy, box[3] - y1)):
        if p == 0:
            if q < 0:
                return 0.0
            continue
        t = q / p
        if p < 0:
            t0 = max(t0, t)
        else:
            t1 = min(t1, t)
        if t0 > t1:
            return 0.0
    return (t1 - t0) * math.hypot(dx, dy)


def _box_item(box: tuple[float, float, float, float], layer: str) -> Item:
    ring = [[box[0], box[1]], [box[2], box[1]], [box[2], box[3]], [box[0], box[3]]]
    return Item("area", None, layer, "area", _ring_strokes(ring), [{"hole": False, "points_mm": ring}])


def part_box(result: dict[str, Any], designator: str) -> tuple[tuple[float, float, float, float], str]:
    for component in result.get("components") or []:
        if component.get("designator") == designator and component.get("bounds_mm"):
            return tuple(component["bounds_mm"]), "component bounding rectangle (IPCB_PrimitiveHelper.BoundingRectangle)"
    pads = [p for p in result.get("pads") or [] if p.get("designator") == designator and p.get("x_mm") is not None]
    if not pads:
        raise SpatialError(f"part {designator} not in the geometry (no component row, no pads)")
    boxes = [item.bbox for item in (pad_item(p, (p.get("layers") or [""])[0]) for p in pads) if item is not None]
    if not boxes:
        raise SpatialError(f"part {designator}: no component bounds and no pad with a size")
    return ((min(b[0] for b in boxes), min(b[1] for b in boxes), max(b[2] for b in boxes), max(b[3] for b in boxes)),
            "pad extent (rotated/offset pad outlines; no component bounds in the geometry)")


def under(result: dict[str, Any], parts: list[str], layer: str, margin: float = 0.0, grid: int = 40) -> dict[str, Any]:
    board = Board(result)
    layer = board.layer(layer)
    boxes, sources = [], []
    for designator in parts:
        box, source = part_box(result, designator)
        boxes.append((box[0] - margin, box[1] - margin, box[2] + margin, box[3] + margin))
        sources.append({"part": designator, "box_mm": [_r(v) for v in boxes[-1]], "outline": source})
    own_nets = {p.get("net") for p in result.get("pads") or [] if p.get("designator") in parts and p.get("net")}
    rows: dict[str, dict[str, Any]] = {}
    seen: set[int] = set()
    for box in boxes:
        area = _box_item(box, layer)
        for item in near_items(board, layer, box):
            if id(item) in seen:
                continue
            if item_gap(item, area)[0] > 0:
                continue
            seen.add(id(item))
            row = rows.setdefault(item.net or "<no net>", {"net": item.net or "<no net>", "own_part_net": item.net in own_nets, "kinds": {},
                                                          "track_length_in_area_mm": 0.0, "objects": []})
            row["kinds"][item.kind] = row["kinds"].get(item.kind, 0) + 1
            if item.kind in ("track", "arc"):
                row["track_length_in_area_mm"] += _union_length(item, boxes)
            if len(row["objects"]) < 8:
                row["objects"].append(item.label())
    # pour/region/fill coverage of the area per net (grid samples)
    samples = [(box[0] + (box[2] - box[0]) * (i + 0.5) / grid, box[1] + (box[3] - box[1]) * (j + 0.5) / grid) for box in boxes for i in range(grid) for j in range(grid)]
    areas = [item for items in [board.items.get(layer) or []] for item in items if item.fill and item.kind != "pad"]
    for point in samples:
        for item in areas:
            if _inside_fill(item, *point):
                row = rows.setdefault(item.net or "<no net>", {"net": item.net or "<no net>", "own_part_net": item.net in own_nets, "kinds": {item.kind: 1},
                                                              "track_length_in_area_mm": 0.0, "objects": [item.label()]})
                row["area_covered_samples"] = row.get("area_covered_samples", 0) + 1
                break
    for row in rows.values():
        row["track_length_in_area_mm"] = _r(row["track_length_in_area_mm"])
        row["net_track_length_on_layer_mm"] = _r(sum(i.length for i in board.items.get(layer) or [] if i.net == row["net"] and i.kind in ("track", "arc")))
        if "area_covered_samples" in row:
            row["area_coverage_percent"] = round(100.0 * row.pop("area_covered_samples") / len(samples), 1)
    ordered = sorted(rows.values(), key=lambda r: (r["own_part_net"], -(r["track_length_in_area_mm"] or 0), r["net"]))
    foreign = [r for r in ordered if not r["own_part_net"]]
    value = _envelope(result, {"query": "under", "parts": parts, "layer": layer, "margin_mm": margin}, [layer],
                      "objects whose copper (edge, not centre line) touches the area = union of the parts' boxes + margin; track_length_in_area_mm = "
                      f"centre-line length inside the area; area_coverage_percent = share of {grid}x{grid} samples per box inside pour/region/fill copper of the net "
                      "(pads not counted); own_part_net = the net is on one of the parts' pads", board)
    value.update({"area": sources, "nets": ordered, "foreign_nets": [r["net"] for r in foreign],
                  "foreign_track_nets": [r["net"] for r in foreign if r["kinds"].get("track") or r["kinds"].get("arc")]})
    return value


def _union_length(item: Item, boxes: list[tuple]) -> float:
    total = 0.0
    for stroke in item.strokes:
        if len(boxes) == 1:
            total += _clip_length(stroke, boxes[0])
            continue
        x1, y1, x2, y2 = stroke[:4]
        length = math.hypot(x2 - x1, y2 - y1)
        steps = max(1, int(length / SAMPLE_STEP_MM))
        inside = sum(1 for k in range(steps) if any(b[0] <= x1 + (x2 - x1) * (k + 0.5) / steps <= b[2] and b[1] <= y1 + (y2 - y1) * (k + 0.5) / steps <= b[3] for b in boxes))
        total += length * inside / steps
    return total


# ----------------------------------------------------------------------------------------------- 2. gaps / 4. clearance

def _samples(item: Item) -> Iterable[tuple[float, float, float, float]]:
    """(x, y, step length, half) along a track/arc centre line."""
    for x1, y1, x2, y2, half in item.strokes:
        length = math.hypot(x2 - x1, y2 - y1)
        steps = max(1, math.ceil(length / SAMPLE_STEP_MM))
        for k in range(steps):
            yield x1 + (x2 - x1) * (k + 0.5) / steps, y1 + (y2 - y1) * (k + 0.5) / steps, length / steps, half


def _neighbours(board: Board, item: Item, reach: float, layer: str | None = None) -> Iterable[Item]:
    seen: set[int] = {id(item)}
    layer = layer or item.layer
    for stroke in item.strokes:
        box = _stroke_box(stroke)
        for other, _ in board.near_strokes(layer, (box[0] - reach, box[1] - reach, box[2] + reach, box[3] + reach)):
            if id(other) not in seen:
                seen.add(id(other))
                yield other
    box = (item.bbox[0] - reach, item.bbox[1] - reach, item.bbox[2] + reach, item.bbox[3] + reach)
    for other in board.filled.get(layer) or []:  # areas containing the item have no edge near it
        if id(other) not in seen and _boxes_touch(other.bbox, box):
            seen.add(id(other))
            yield other


def near(result: dict[str, Any], net: str, within: float, layers: list[str] | None = None, plan_view: bool = False,
         kinds: set[str] | None = None) -> dict[str, Any]:
    if kinds is not None:
        bad = sorted(set(kinds) - NEAR_KINDS)
        if bad or not kinds:
            raise SpatialError(f"--kinds {sorted(kinds)}: unknown {bad}; allowed {sorted(NEAR_KINDS)} (singular)")
    board = Board(result)
    if net not in board.nets():
        raise SpatialError(f"net {net!r} has no copper in the geometry")
    chosen = [board.layer(name) for name in layers] if layers else [name for name in board.stack if any(i.net == net for i in board.items.get(name) or [])]
    rows: dict[tuple[str, str], dict[str, Any]] = {}
    for layer in chosen:
        for item in [i for i in board.items.get(layer) or [] if i.net == net]:
            others = [o for other_layer in (board.stack if plan_view else [layer]) for o in _neighbours(board, item, within, other_layer)
                      if o.net != net and (not kinds or o.kind in kinds)]
            for other in others:
                gap, where = item_gap(item, other)
                if gap > within:
                    continue
                key = (layer, other.layer, other.net or "<no net>")
                row = rows.setdefault(key, {"layer": layer, "other_layer": other.layer, "net": key[2], "min_gap_mm": math.inf, "at_mm": None, "objects": set(), "parallel_length_mm": 0.0})
                if gap < row["min_gap_mm"]:
                    row["min_gap_mm"], row["at_mm"], row["closest"] = gap, [_r(where[0]), _r(where[1])], f"{item.label()} / {other.label()}"
                    row["approx"] = item.approx or other.approx
                row["objects"].add(other.kind)
            if item.kind in ("track", "arc"):
                by_net: dict[tuple[str, str], list[Item]] = {}
                for other in others:
                    by_net.setdefault((other.layer, other.net or "<no net>"), []).append(other)
                for (other_layer, other_net), group in by_net.items():
                    if (layer, other_layer, other_net) not in rows:
                        continue
                    run = 0.0
                    for x, y, step, half in _samples(item):
                        probe = Item("probe", None, layer, "", [(x, y, x, y, half)])
                        if any(item_gap(probe, o)[0] <= within for o in group):
                            run += step
                    rows[(layer, other_layer, other_net)]["parallel_length_mm"] += run
    out, decided = [], []
    for row in rows.values():
        row.update({"min_gap_mm": _r(row["min_gap_mm"]), "parallel_length_mm": _r(row["parallel_length_mm"]), "objects": sorted(row["objects"])})
        approx = row.pop("approx", None)
        if approx:
            row["min_gap_note"] = approx[1]
            decided.append((approx[0], f"{row['layer']}/{row['other_layer']} {row['net']}: {approx[1]}"))
        out.append(row)
    out.sort(key=lambda r: (board.stack.index(r["layer"]) if r["layer"] in board.stack else 99, r["min_gap_mm"]))
    if plan_view:
        out.sort(key=lambda r: r["min_gap_mm"])
    value = _envelope(result, {"query": "gaps", "net": net, "within_mm": within, "layers": layers, "plan_view": plan_view, "kinds": sorted(kinds) if kinds else None}, list(board.stack) if plan_view else chosen,
                      f"edge-to-edge copper gap (tracks/arcs/pads/vias/pours/regions/fills) per layer pair; "
                      + ("plan view: copper on every layer is projected onto the net's layer (other_layer says where it is; no vertical distance); " if plan_view else "same layer only; ") +
                      f"parallel_length_mm = length of {net}'s track/arc centre line (sampled every {SAMPLE_STEP_MM} mm) whose copper is within {within} mm of that net; "
                      f"arcs as chords (sagitta <= {ARC_SAGITTA_MM} mm)", board, extra_reasons=[t for hard, t in decided if hard])
    value["warnings"] += [t for hard, t in decided if not hard]
    value["neighbours"] = out
    return value


CLEARANCE_BUDGET_S = 20.0          # wall-clock bound; hit -> indeterminate, min gap = best found (upper bound)
CLEARANCE_MAX_PAIRS = 5_000_000    # stroke-pair evaluations bound (same)
MAX_REACH_MM = 1000.0              # search radius cap (a board edge to edge)


def _box_gap(a: tuple, b: tuple) -> float:
    return math.hypot(max(0.0, b[0] - a[2], a[0] - b[2]), max(0.0, b[1] - a[3], a[1] - b[3]))


def _min_gap(a_items: list[Item], b_items: list[Item], *, deadline: float, max_pairs: int) -> tuple[dict[str, Any], str | None]:
    """Smallest edge-to-edge gap between two item sets on one layer: containment first (gap 0), then a stroke grid
    of the --to side searched around each --from stroke within the best gap so far (bounding boxes prune every pair
    that cannot beat it; stops at 0). Returns (row, bound reason or None)."""
    import time
    best: dict[str, Any] = {"min_gap_mm": math.inf}

    def take(gap: float, where: tuple, a: Item, b: Item) -> None:
        best.update({"min_gap_mm": gap, "at_mm": [_r(where[0]), _r(where[1])], "from": f"{a.net}: {a.label()}",
                     "to": f"{b.net}: {b.label()}", "approx": a.approx or b.approx})

    fills: dict[int, _FillIndex] = {}

    def inside(item: Item, x: float, y: float) -> bool:
        if not item.fill or not (item.bbox[0] <= x <= item.bbox[2] and item.bbox[1] <= y <= item.bbox[3]):
            return False
        index = fills.get(id(item))
        if index is None:
            index = fills[id(item)] = _FillIndex(item.fill)
        return index.contains(x, y)

    # one item wholly inside the other's area: no edges near each other, gap 0 (a short)
    for a in a_items:
        if time.monotonic() > deadline:
            return best, "search stopped at the time bound during the containment check"
        for b in b_items:
            if not _boxes_touch(a.bbox, b.bbox):
                continue
            if inside(b, a.strokes[0][0], a.strokes[0][1]):
                take(0.0, a.strokes[0][:2], a, b)
                return best, None
            if inside(a, b.strokes[0][0], b.strokes[0][1]):
                take(0.0, b.strokes[0][:2], a, b)
                return best, None
    grid: dict[tuple[int, int], list[tuple[Item, int]]] = {}
    for b in b_items:
        for index, stroke in enumerate(b.strokes):
            for cell in _cells(_stroke_box(stroke)):
                grid.setdefault(cell, []).append((b, index))
    occupied = list(grid)
    total_box = (min(i.bbox[0] for i in b_items), min(i.bbox[1] for i in b_items),
                 max(i.bbox[2] for i in b_items), max(i.bbox[3] for i in b_items))
    # the first radius is the gap between the bounding boxes of the two sets, not a 1, 4, 16 ... mm walk
    reach = max(1.0, min(_box_gap(a.bbox, total_box) for a in a_items) + 0.001)
    pairs = steps = 0

    def candidates(box: tuple, r: float) -> Iterable[tuple[int, int]]:
        lo_x, lo_y = math.floor((box[0] - r) / CELL_MM), math.floor((box[1] - r) / CELL_MM)
        hi_x, hi_y = math.floor((box[2] + r) / CELL_MM), math.floor((box[3] + r) / CELL_MM)
        if (hi_x - lo_x + 1) * (hi_y - lo_y + 1) > len(occupied):     # a huge search box: walk occupied cells only
            return (c for c in occupied if lo_x <= c[0] <= hi_x and lo_y <= c[1] <= hi_y)
        return ((x, y) for x in range(lo_x, hi_x + 1) for y in range(lo_y, hi_y + 1))

    while True:
        for a in a_items:
            for sa in a.strokes:
                box = _stroke_box(sa)
                seen: set[tuple[int, int]] = set()
                for cell in candidates(box, min(reach, best["min_gap_mm"])):
                    steps += 1
                    if steps % 1024 == 0 and time.monotonic() > deadline:
                        return best, f"search stopped at the time bound after {pairs} stroke pairs"
                    for b, index in grid.get(cell, ()):
                        key = (id(b), index)
                        if key in seen:
                            continue
                        seen.add(key)
                        sb = b.strokes[index]
                        if _box_gap(box, _stroke_box(sb)) >= best["min_gap_mm"]:
                            continue
                        pairs += 1
                        if pairs > max_pairs:
                            return best, f"search stopped at the pair bound after {max_pairs} stroke pairs"
                        gap, where = stroke_gap(sa, sb)
                        if gap < best["min_gap_mm"]:
                            take(gap, where, a, b)
                            if gap <= 0.0:
                                return best, None
        # every pair closer than the best found lies within reach >= that gap: the pass just done was exact
        if best["min_gap_mm"] <= reach:
            return best, None
        if reach >= MAX_REACH_MM:
            return best, (None if best["min_gap_mm"] != math.inf else f"no copper of the other set within {MAX_REACH_MM:g} mm")
        reach = min(MAX_REACH_MM, best["min_gap_mm"] + 0.001 if best["min_gap_mm"] != math.inf else reach * 4)


def clearance(result: dict[str, Any], source: str, target: str, layers: list[str] | None = None,
              design: dict[str, Any] | None = None, *, budget_s: float = CLEARANCE_BUDGET_S,
              max_pairs: int = CLEARANCE_MAX_PAIRS) -> dict[str, Any]:
    board = Board(result)
    shown_source, shown_target = source, target
    design = _as_design(design)
    plain_a, exact_a, from_selectors = resolve_selectors(source, design)
    plain_b, exact_b, to_selectors = resolve_selectors(target, design)
    a_nets, b_nets = _select(board, plain_a, exact_a, source), _select(board, plain_b, exact_b, target)
    overlap = a_nets & b_nets
    if overlap:
        shown = sorted(overlap)
        raise SpatialError(f"--from and --to share {len(shown)} net(s) {shown[:NETS_SHOWN]}" + (" ..." if len(shown) > NETS_SHOWN else ""))
    chosen = [board.layer(name) for name in layers] if layers else list(board.stack)
    import time
    began = time.monotonic()
    rows = []
    bounds: list[str] = []
    for layer in chosen:
        a_items = [i for i in board.items.get(layer) or [] if i.net in a_nets]
        b_items = [i for i in board.items.get(layer) or [] if i.net in b_nets]
        if not a_items or not b_items:
            rows.append({"layer": layer, "min_gap_mm": None, "note": "no copper of " + ("--from" if not a_items else "--to") + " on this layer"})
            continue
        best, bound = _min_gap(a_items, b_items, deadline=began + budget_s, max_pairs=max_pairs)
        best["layer"] = layer
        if bound:
            bounds.append(f"{layer}: {bound}")
            best["min_gap_note_bound"] = "search bound hit: min_gap_mm is the smallest gap found so far (an upper bound)"
        best["min_gap_mm"] = _r(best["min_gap_mm"])
        rows.append({"layer": layer, **{k: v for k, v in best.items() if k != "layer"}})
    value = _envelope(result, {"query": "clearance", "from": _echo_spec(shown_source), "to": _echo_spec(shown_target), "layers": layers}, chosen,
                      "smallest edge-to-edge copper gap per layer between any object of the --from nets and any of the --to nets (same layer); "
                      "search radius grows 1, 4, 16 ... mm until a pair is found, then one pass with radius >= the gap found (exact minimum); "
                      "the --to strokes are indexed per layer and pairs whose bounding boxes cannot beat the best gap are skipped; "
                      f"bounded by {budget_s:g} s / {max_pairs} stroke pairs (then indeterminate, minimum = upper bound)", board,
                      extra_reasons=[f"{r['layer']}: {r['approx'][1]}" for r in rows if r.get("approx") and r["approx"][0]]
                      + [f"clearance {b}: the minimum is an upper bound" for b in bounds])
    for row in rows:
        approx = row.pop("approx", None)
        if approx:
            row["min_gap_note"] = approx[1]
            if not approx[0]:
                value["warnings"].append(f"{row['layer']}: {approx[1]}")
    # summarised: the per-layer rows name the closest pair; the full sets are the inputs (or the selectors) themselves
    value.update({"from_nets": sorted(a_nets)[:NETS_SHOWN], "from_nets_count": len(a_nets),
                  "to_nets": sorted(b_nets)[:NETS_SHOWN], "to_nets_count": len(b_nets), "per_layer": rows})
    if from_selectors or to_selectors:
        value["selectors"] = from_selectors + to_selectors
        value["island_settings"] = design.settings()
        if design.warnings:
            value["design_warnings"] = list(design.warnings)     # snapshot stale/drift/missing-library lines
        digest = str(result.get("native_sha256") or "").removeprefix("sha256:")
        if design.pcb_sha256 is None:
            value["warnings"].append(f"selectors resolved from {design.source}: cannot check it is the same revision as "
                                     "this geometry (no PcbDoc hash in it)")
        elif digest not in design.pcb_sha256:
            value["indeterminate_reasons"].append(
                f"selectors were resolved from {design.source}, which holds another revision of the PcbDoc "
                f"(geometry sha256 {digest[:12] or '?'}, design {', '.join(sorted(h[:12] for h in design.pcb_sha256)) or 'none'}): "
                "the island/class nets may not match this copper; refetch one of them")
            value["status"] = "indeterminate"
    return value


# ----------------------------------------------------------------------------------------------- 3. net

def _ring_area(points: list[list[float]]) -> float:
    return abs(sum(points[i][0] * points[(i + 1) % len(points)][1] - points[(i + 1) % len(points)][0] * points[i][1] for i in range(len(points)))) / 2


def net_summary(result: dict[str, Any], net: str) -> dict[str, Any]:
    board = Board(result)
    layers = []
    for layer in board.stack:
        items = [i for i in board.items.get(layer) or [] if i.net == net]
        lines = [i for i in items if i.kind in ("track", "arc")]
        pours = [i for i in items if i.kind == "pour"]
        regions = [i for i in items if i.kind not in ("track", "arc", "pad", "via", "pour")]
        if not items:
            continue
        pour_area = sum(_ring_area(c["points_mm"]) * (-1 if c.get("hole") else 1) for i in pours for c in i.fill or [])
        region_area = sum(_ring_area(c["points_mm"]) * (-1 if c.get("hole") else 1) for i in regions for c in i.fill or [])
        track_area = sum(i.length * (i.width or 0) for i in lines)
        layers.append({"layer": layer, "track_length_mm": _r(sum(i.length for i in lines)), "tracks": sum(1 for i in lines if i.kind == "track"),
                       "arcs": sum(1 for i in lines if i.kind == "arc"),
                       "width_mm": [_r(min(i.width for i in lines)), _r(max(i.width for i in lines))] if lines else None,
                       "pour_pieces": len(pours), "pour_area_mm2": _r(pour_area, 2),
                       "regions": len(regions), "region_area_mm2": _r(region_area, 2),
                       "pour_share_percent": round(100 * pour_area / (pour_area + region_area + track_area), 1) if pour_area + region_area + track_area > 0 else None})
    vias = [v for v in result.get("vias") or [] if v.get("net") == net]
    pads = sorted(f"{p.get('designator')}.{p.get('pin')}" for p in result.get("pads") or [] if p.get("net") == net)
    if not layers and not vias and not pads:
        raise SpatialError(f"net {net!r} has no copper in the geometry")
    value = _envelope(result, {"query": "net", "net": net}, [row["layer"] for row in layers],
                      "track_length = sum of track lengths + arc lengths per layer (centre line); pour_area = poured polygon pieces of the net (holes subtracted); "
                      "region_area = free copper regions/fills of the net (teardrops, pad shapes, hand-drawn copper); "
                      "pour_share = pour area / (pour area + region area + track length x width)", board)
    value.update({"net": net, "per_layer": layers, "total_track_length_mm": _r(sum(r["track_length_mm"] or 0 for r in layers)),
                  "vias": len(vias), "via_spans": sorted({f"{v.get('high_layer')}-{v.get('low_layer')}" for v in vias}),
                  "pads": pads, "pad_count": len(pads)})
    return value


# ----------------------------------------------------------------------------------------------- 5. distance

def _find_pad(result: dict[str, Any], ref: str) -> dict[str, Any]:
    from .etch_design import split_pin
    designator, pin = split_pin(ref)
    pads = [p for p in result.get("pads") or [] if p.get("designator") == designator and p.get("pin") == pin]
    if not pads:
        raise SpatialError(f"pad {ref} not in the geometry (DESIGNATOR-PIN, e.g. U1-5)")
    return pads[0]


DISTANCE_BUDGET_S = 20.0       # wall-clock bound of the routed search; hit -> indeterminate with the reason
DISTANCE_MAX_STATES = 400_000  # search-state bound (same)
_TOUCH_MM = 0.001
_BAND_MM = 0.5
_AREA_KINDS = {"pour", "region", "fill"}


class _FillIndex:
    """Point-in-piece for one filled item, with its edges bucketed in horizontal bands (a pour has thousands of edges;
    a ray test then only looks at the edges of one band). Same rule as ``inside_piece``: inside an outer contour and
    in none of the holes."""
    __slots__ = ("bands", "holes")

    def __init__(self, contours: list[dict]):
        self.bands: dict[int, list[tuple]] = {}
        self.holes: list[bool] = []
        for index, contour in enumerate(contours):
            ring = [p for p in contour.get("points_mm") or [] if p and p[0] is not None and p[1] is not None]
            self.holes.append(bool(contour.get("hole")))
            if len(ring) < 3:
                continue
            for i, (x1, y1) in enumerate(ring):
                x2, y2 = ring[(i + 1) % len(ring)]
                if y1 == y2:
                    continue
                for band in range(math.floor(min(y1, y2) / _BAND_MM), math.floor(max(y1, y2) / _BAND_MM) + 1):
                    self.bands.setdefault(band, []).append((x1, y1, x2, y2, index))

    def contains(self, x: float, y: float) -> bool:
        parity: dict[int, bool] = {}
        for x1, y1, x2, y2, index in self.bands.get(math.floor(y / _BAND_MM), ()):
            if (y1 > y) != (y2 > y) and x < x1 + (y - y1) * (x2 - x1) / (y2 - y1):
                parity[index] = not parity.get(index, False)
        inside = [index for index, odd in parity.items() if odd]
        return any(not self.holes[i] for i in inside) and not any(self.holes[i] for i in inside)


def _centre(item: Item) -> tuple[float, float]:
    return ((item.bbox[0] + item.bbox[2]) / 2, (item.bbox[1] + item.bbox[3]) / 2)


class _NetGraph:
    """The copper of one net as a lazily built touch graph: neighbours of an object are found (and cached) only when the
    search reaches it, through a stroke grid of this net alone, with an early exit per pair (first touching stroke)."""

    def __init__(self, board: Board, net: str):
        self.nodes: list[Item] = [i for layer in board.stack for i in board.items.get(layer) or [] if i.net == net]
        self.grid: dict[str, dict[tuple[int, int], list[tuple[int, int]]]] = {}
        self.on_layer: dict[str, list[int]] = {}
        for k, node in enumerate(self.nodes):
            self.on_layer.setdefault(node.layer, []).append(k)
            cells = self.grid.setdefault(node.layer, {})
            for index, stroke in enumerate(node.strokes):
                for cell in _cells(_stroke_box(stroke)):
                    cells.setdefault(cell, []).append((k, index))
        self.joins: dict[int, list[int]] = {}
        by_join: dict[tuple, list[int]] = {}
        for k, node in enumerate(self.nodes):
            if node.kind in ("pad", "via") and node.join is not None:
                by_join.setdefault(node.join, []).append(k)
        for group in by_join.values():  # a via/through pad joins its layers (same unique id or exact same x/y only)
            for k in group:
                self.joins[k] = [g for g in group if g != k]
        self._fills: dict[int, _FillIndex] = {}
        self._touch: dict[int, list[tuple[int, tuple[float, float]]]] = {}

    def _inside(self, k: int, x: float, y: float) -> bool:
        node = self.nodes[k]
        if not node.fill or not (node.bbox[0] <= x <= node.bbox[2] and node.bbox[1] <= y <= node.bbox[3]):
            return False
        index = self._fills.get(k)
        if index is None:
            index = self._fills[k] = _FillIndex(node.fill)
        return index.contains(x, y)

    def _contact(self, container: int, inner: Item, fallback: tuple[float, float]) -> tuple[float, float]:
        """Where a path crosses from an object lying inside an area into it: the inner object's centre when that is
        inside too (a pad in a pour: its centre), else the point that proved the overlap."""
        centre = _centre(inner)
        return centre if self._inside(container, *centre) else fallback

    def touching(self, k: int) -> list[tuple[int, tuple[float, float]]]:
        """(neighbour, a point where their copper touches) for every same-net object touching object k."""
        cached = self._touch.get(k)
        if cached is not None:
            return cached
        node = self.nodes[k]
        found: dict[int, tuple[float, float]] = {}
        cells = self.grid.get(node.layer) or {}
        for stroke in node.strokes:
            box = _stroke_box(stroke)
            box = (box[0] - _TOUCH_MM, box[1] - _TOUCH_MM, box[2] + _TOUCH_MM, box[3] + _TOUCH_MM)
            for cell in _cells(box):
                for m, index in cells.get(cell, ()):
                    if m == k or m in found:
                        continue
                    other = self.nodes[m].strokes[index]
                    if not _boxes_touch(box, _stroke_box(other)):
                        continue
                    gap, point = stroke_gap(stroke, other)
                    if gap <= _TOUCH_MM:
                        found[m] = point
        # no edge near each other: one may still lie wholly inside the other's filled area
        px, py = node.strokes[0][0], node.strokes[0][1]
        for m in self.on_layer.get(node.layer) or ():
            if m == k or m in found:
                continue
            other = self.nodes[m]
            if not _boxes_touch(node.bbox, other.bbox):
                continue
            if other.fill and self._inside(m, px, py):
                found[m] = self._contact(m, node, (px, py))
            elif node.fill and self._inside(k, other.strokes[0][0], other.strokes[0][1]):
                found[m] = self._contact(k, other, (other.strokes[0][0], other.strokes[0][1]))
        out = list(found.items())
        for m in self.joins.get(k, ()):
            if m not in found:
                out.append((m, _centre(node)))
        self._touch[k] = out
        return out


def _along(node: Item, point: tuple[float, float]) -> float:
    """Centre-line position (mm from the first stroke start) of the point of a track/arc closest to `point`."""
    best, at, run = math.inf, 0.0, 0.0
    for x1, y1, x2, y2, _half in node.strokes:
        length = math.hypot(x2 - x1, y2 - y1)
        d, cx, cy = _seg_point(point[0], point[1], x1, y1, x2, y2)
        if d < best:
            best, at = d, run + math.hypot(cx - x1, cy - y1)
        run += length
    return at


def _cost(node: Item, entry: tuple[float, float], exit_: tuple[float, float]) -> float:
    """Length charged for crossing one object from entry to exit: never less than the straight line between them (so the
    routed total is never below the pad-to-pad straight distance). Tracks/arcs: the centre-line length between the
    projections of entry and exit (at least the straight line); pads/vias/areas: the straight line."""
    straight = math.hypot(exit_[0] - entry[0], exit_[1] - entry[1])
    if node.kind in ("track", "arc"):
        return max(abs(_along(node, exit_) - _along(node, entry)), straight)
    return straight


def distance(result: dict[str, Any], start: str, goal: str, *, budget_s: float = DISTANCE_BUDGET_S,
             max_states: int = DISTANCE_MAX_STATES, trace: bool = False) -> dict[str, Any]:
    import time
    began = time.monotonic()
    board = Board(result)
    a, b = _find_pad(result, start), _find_pad(result, goal)
    straight = math.hypot(a["x_mm"] - b["x_mm"], a["y_mm"] - b["y_mm"])
    nets = {a.get("net"), b.get("net")} - {None}
    used = [n for n in board.stack if any(i.net in nets for i in board.items.get(n) or [])] or list(board.stack)
    if len(used) > 1:  # vias/through pads may join a plane layer between the net's layers (planes hold no items): keep them considered
        span = [board.stack.index(n) for n in used]
        planes = {n for n in board.stack[min(span):max(span) + 1] if board.kinds.get(n) == "plane"}
        used = [n for n in board.stack if n in set(used) | planes]
    value = _envelope(result, {"query": "distance", "from": start, "to": goal}, used,
                      "straight = pad centre to pad centre (plan view); routed = shortest path over the net's copper (A* over the "
                      "objects whose copper touches: gap 0 on a layer, vias/through pads join layers). Each object on the path is "
                      "charged at least the straight line between where the path enters and leaves it: a track/arc the centre-line "
                      "length between those points, a pad/via the straight line, a pour/region/fill the straight line across it (a lower "
                      "bound of the real path inside it, stated as through_pour); so routed >= straight always. Separate pad "
                      "objects sharing DESIGNATOR.PIN join only where their copper touches", board, kinds=("pads", "vias", "tracks", "arcs"))
    value.update({"from": start, "to": goal, "from_net": a.get("net"), "to_net": b.get("net"), "straight_mm": _r(straight), "routed_mm": None})
    if not a.get("net") or a.get("net") != b.get("net"):
        value["routed_note"] = "pads are on different nets: no routed length"
        return value
    graph = _NetGraph(board, a["net"])
    nodes = graph.nodes
    centre_a, centre_b = (a["x_mm"], a["y_mm"]), (b["x_mm"], b["y_mm"])
    targets = {k for k, n in enumerate(nodes) if n.kind == "pad" and n.ref == goal}

    def h(point: tuple[float, float]) -> float:
        return math.hypot(point[0] - centre_b[0], point[1] - centre_b[1])

    GOAL = -1
    best: dict[tuple, float] = {}
    previous: dict[tuple, tuple | None] = {}
    heap: list[tuple[float, float, tuple]] = []
    for k, n in enumerate(nodes):
        if n.kind == "pad" and n.ref == start:
            state = (k, centre_a)
            best[state], previous[state] = 0.0, None
            heapq.heappush(heap, (h(centre_a), 0.0, state))
    reached, states, bound = None, 0, None
    while heap:
        _, d, state = heapq.heappop(heap)
        if d > best.get(state, math.inf):
            continue
        if state[0] == GOAL:
            reached = state
            break
        states += 1
        if states > max_states:
            bound = f"search stopped after {max_states} states"
            break
        if states % 512 == 0 and time.monotonic() - began > budget_s:
            bound = f"search stopped at the {budget_s:g} s time bound after {states} states"
            break
        k, entry = state
        node = nodes[k]
        if k in targets:
            total = d + _cost(node, entry, centre_b)
            if total < best.get((GOAL, centre_b), math.inf):
                best[(GOAL, centre_b)], previous[(GOAL, centre_b)] = total, state
                heapq.heappush(heap, (total, total, (GOAL, centre_b)))
        for m, point in graph.touching(k):
            nd = d + _cost(node, entry, point)
            nxt = (m, (round(point[0], 4), round(point[1], 4)))
            if nd < best.get(nxt, math.inf) - 1e-12:
                best[nxt], previous[nxt] = nd, state
                heapq.heappush(heap, (nd + h(nxt[1]), nd, nxt))
    value["search"] = {"states": states, "objects_on_net": len(nodes), "objects_expanded": len(graph._touch),
                       "seconds": round(time.monotonic() - began, 2)}
    if reached is None:
        if bound:
            value["routed_note"] = f"routed length not determined: {bound}"
            value["indeterminate_reasons"].append(f"routed search bound hit ({bound}); routed_mm unknown, not absent")
            value["status"] = "indeterminate"
        else:
            value["routed_note"] = "no copper path between the pads in this geometry (unrouted, or joined only through a plane layer)"
        return value
    path, chain, state = [], [], previous[reached]
    while state is not None:
        path.append(nodes[state[0]])
        chain.append(state)
        state = previous[state]
    path.reverse()
    chain.reverse()
    if trace:
        value["_trace"] = [(nodes[k].label(), nodes[k].layer, entry, round(best[(k, entry)], 3)) for k, entry in chain]
    routed = best[reached]
    value["routed_mm"] = _r(routed)
    through = [n.label() for n in path if n.kind in _AREA_KINDS]
    value["path"] = {"objects": len(path), "layers": sorted({n.layer for n in path}), "vias": len({n.ref for n in path if n.kind == "via"}),
                     "through_pour": through[:5]}
    if through:
        value["routed_lower_bound"] = True
        value["routed_note"] = "path runs through area copper; inside it the straight line is counted (a lower bound)"
        value["indeterminate_reasons"].append(f"the routed path runs through area copper {through[:5]}: inside it the straight line "
                                              "between entry and exit is counted, so routed_mm is a lower bound (never below straight)")
        value["status"] = "indeterminate"
    # entry points are rounded to 1e-4 mm per hop: allow that much per hop before calling it a model error
    if routed + 1e-6 + 1.5e-4 * len(chain) < straight:  # cannot happen with the cost model above; never unflagged
        value["routed_lower_bound"] = True
        value["indeterminate_reasons"].append(f"routed {routed:.3f} mm < straight {straight:.3f} mm: model error, routed is not a length")
        value["status"] = "indeterminate"
    return value


# ----------------------------------------------------------------------------------------------- 6. pair

def pair(result: dict[str, Any], net_a: str, net_b: str, coupled_within: float | None = None, layers: list[str] | None = None) -> dict[str, Any]:
    board = Board(result)
    for net in (net_a, net_b):
        if net not in board.nets():
            raise SpatialError(f"net {net!r} has no copper in the geometry")
    chosen = [board.layer(name) for name in layers] if layers else [n for n in board.stack if any(i.net in (net_a, net_b) for i in board.items.get(n) or [])]
    widths = [i.width for layer in chosen for i in board.items.get(layer) or [] if i.net in (net_a, net_b) and i.width]
    threshold = coupled_within if coupled_within is not None else round(3 * max(widths or [0.2]), 3)
    gaps, coupled, uncoupled, loop_area = [], 0.0, 0.0, 0.0
    per_layer: dict[str, dict[str, float]] = {}
    for layer in chosen:
        others = [i for i in board.items.get(layer) or [] if i.net == net_b and i.kind in ("track", "arc", "pad", "via")]
        for item in [i for i in board.items.get(layer) or [] if i.net == net_a and i.kind in ("track", "arc")]:
            near_b = [o for o in _neighbours(board, item, threshold) if o.net == net_b]
            for x, y, step, half in _samples(item):
                probe = Item("probe", None, layer, "", [(x, y, x, y, half)])
                gap = min((item_gap(probe, o) for o in near_b), default=(math.inf, (0, 0)), key=lambda g: g[0])[0]
                row = per_layer.setdefault(layer, {"coupled_mm": 0.0, "uncoupled_mm": 0.0})
                if gap <= threshold:
                    gaps.append(gap)
                    coupled += step
                    row["coupled_mm"] += step
                    # centre-to-centre spacing ~ gap + both half widths (other half taken as this half)
                    loop_area += step * (gap + 2 * half)
                else:
                    uncoupled += step
                    row["uncoupled_mm"] += step
        del others
    gaps.sort()
    value = _envelope(result, {"query": "pair", "nets": [net_a, net_b], "coupled_within_mm": threshold, "layers": layers}, chosen,
                      f"{net_a}'s track/arc centre line sampled every {SAMPLE_STEP_MM} mm; a sample is coupled when {net_b}'s copper on the same layer is within "
                      f"{threshold} mm edge to edge; spacing stats over coupled samples (edge gap); loop_area = sum(step x centre spacing) over coupled samples, "
                      "centre spacing = gap + 2 x half width (equal widths assumed); uncoupled parts and vertical via loops are not in the area", board)
    value.update({"coupled_length_mm": _r(coupled), "uncoupled_length_mm": _r(uncoupled),
                  "gap_mm": {"min": _r(gaps[0]), "median": _r(gaps[len(gaps) // 2]), "max": _r(gaps[-1])} if gaps else None,
                  "loop_area_mm2": _r(loop_area, 2),
                  "per_layer": [{"layer": k, **{n: _r(v) for n, v in row.items()}} for k, row in per_layer.items()]})
    return value


# ----------------------------------------------------------------------------------------------- 7. reference

def reference(result: dict[str, Any], net: str, reference_nets: str) -> dict[str, Any]:
    """reference_nets is required (netgraph has no ground classifier): names/globs, or '@ground' (name-based etch islands class)."""
    board = Board(result)
    if net not in board.nets():
        raise SpatialError(f"net {net!r} has no copper in the geometry")
    if not reference_nets:
        raise SpatialError("--reference-nets is required (e.g. GND,AGND or @ground)")
    ref_nets = _match_nets(board, reference_nets)
    if net in ref_nets:
        raise SpatialError(f"{net} is one of the reference nets")
    stack = board.stack
    rows, interruptions = [], []
    planes_touched = set()
    for li, layer in enumerate(stack):
        lines = [i for i in board.items.get(layer) or [] if i.net == net and i.kind in ("track", "arc")]
        if not lines:
            continue
        adjacent = [stack[k] for k in (li - 1, li + 1) if 0 <= k < len(stack)]
        for neighbour in adjacent:
            if board.kinds.get(neighbour) == "plane":
                planes_touched.add(neighbour)
            areas = [i for i in board.items.get(neighbour) or [] if i.fill and i.kind != "pad"]
            covered: dict[str, float] = {}
            total = 0.0
            gap_start = None
            for item in lines:
                for x, y, step, _half in _samples(item):
                    total += step
                    hits = [a for a in areas if _inside_fill(a, x, y)]
                    ok = any(a.net in ref_nets for a in hits)
                    name = next((a.net for a in hits if a.net in ref_nets), None) or next((a.net or "<no net>" for a in hits), None)
                    covered[name or "<none>"] = covered.get(name or "<none>", 0.0) + step
                    if not ok and gap_start is None:
                        gap_start = (x, y, item.label() + (f" over {name}" if name else ""))
                    elif ok and gap_start is not None:
                        interruptions.append({"layer": layer, "reference_layer": neighbour, "from_mm": [_r(gap_start[0]), _r(gap_start[1])], "to_mm": [_r(x), _r(y)], "object": gap_start[2]})
                        gap_start = None
                if gap_start is not None:
                    interruptions.append({"layer": layer, "reference_layer": neighbour, "from_mm": [_r(gap_start[0]), _r(gap_start[1])], "to_mm": None, "object": gap_start[2]})
                    gap_start = None
            rows.append({"layer": layer, "reference_layer": neighbour, "reference_kind": board.kinds.get(neighbour),
                         "share_percent": {k: round(100 * v / total, 1) for k, v in sorted(covered.items(), key=lambda kv: -kv[1])}})
    extra = [f"{p} is a plane layer: plane copper is not described, so its reference/voids are unknown" for p in sorted(planes_touched)]
    value = _envelope(result, {"query": "reference", "net": net, "reference_nets": reference_nets}, sorted({r["reference_layer"] for r in rows}),
                      f"{net}'s track/arc centre line sampled every {SAMPLE_STEP_MM} mm; each sample looks straight down/up to the adjacent stack layers "
                      "and records the net of pour/region/fill copper there (<none> = no area copper); interruptions = runs of samples NOT over "
                      "reference-net copper (no copper, or copper of any other net, e.g. a supply pour)",
                      board, extra_reasons=extra)
    value.update({"net": net, "reference_nets_matched": sorted(ref_nets), "per_layer": rows, "interruptions": interruptions[:200], "interruptions_total": len(interruptions)})
    return value


# ----------------------------------------------------------------------------------------------- text output

def format_text(value: dict[str, Any]) -> list[str]:
    query = value["query"]["query"]
    lines = [f"{query}: {json.dumps({k: v for k, v in value['query'].items() if k != 'query' and v is not None})}  [mm, layers {', '.join(value['layers_considered'])}]"]
    if query == "under":
        for area in value["area"]:
            lines.append(f"  area {area['part']}: {area['box_mm']} ({area['outline']})")
        lines.append(f"  {'net':<24} {'own':<4} {'track mm':>9} {'net mm':>8} {'cover %':>8}  kinds   (track mm = inside the area, net mm = net's whole track length on the layer)")
        for row in value["nets"]:
            lines.append(f"  {row['net']:<24} {'yes' if row['own_part_net'] else 'no':<4} {row['track_length_in_area_mm'] or 0:>9.2f} {row['net_track_length_on_layer_mm'] or 0:>8.2f} "
                         f"{row.get('area_coverage_percent', 0):>8.1f}  {', '.join(f'{k} x{v}' for k, v in sorted(row['kinds'].items()))}")
    elif query == "gaps":
        lines.append(f"  {'layer':<12} {'net':<24} {'gap mm':>7} {'parallel mm':>11}  at / closest")
        for row in value["neighbours"]:
            where = row["layer"] if row["other_layer"] == row["layer"] else f"{row['layer']}/{row['other_layer']}"
            lines.append(f"  {where:<12} {row['net']:<24} {row['min_gap_mm']:>7.3f} {row['parallel_length_mm']:>11.2f}  {row['at_mm']} {row.get('closest', '')}")
    elif query == "clearance":
        for row in value["per_layer"]:
            lines.append(f"  {row['layer']:<12} " + (f"{row['min_gap_mm']:.3f} mm at {row.get('at_mm')}  {row.get('from')} <-> {row.get('to')}" if row.get("min_gap_mm") is not None else row.get("note", "-")))
    elif query == "net":
        lines.append(f"  pads {value['pad_count']}, vias {value['vias']} {value['via_spans']}, track {value['total_track_length_mm']} mm")
        for row in value["per_layer"]:
            lines.append(f"  {row['layer']:<12} track {row['track_length_mm']:>8.2f} mm  n={row['tracks']}+{row['arcs']} arcs  width {row['width_mm']}  "
                         f"pour {row['pour_pieces']} pieces {row['pour_area_mm2']} mm2 ({row['pour_share_percent']} %)  regions {row['regions']} {row['region_area_mm2']} mm2")
    elif query == "distance":
        lines.append(f"  straight {value['straight_mm']} mm, routed {value['routed_mm']} mm  {value.get('routed_note', '')}  {value.get('path', '')}")
    elif query == "pair":
        lines.append(f"  coupled {value['coupled_length_mm']} mm, uncoupled {value['uncoupled_length_mm']} mm, gap {value['gap_mm']}, loop area {value['loop_area_mm2']} mm2")
    elif query == "reference":
        for row in value["per_layer"]:
            lines.append(f"  {row['layer']:<12} -> {row['reference_layer']:<12} {row['share_percent']}")
        lines.append(f"  interruptions: {value['interruptions_total']}")
    lines.append(f"  status: {value['status']}" + (f" -- {'; '.join(value['indeterminate_reasons'])}" if value["indeterminate_reasons"] else ""))
    for warning in value["warnings"]:
        lines.append(f"  warning: {warning}")
    return lines


QUERIES = ("geometry", "under", "gaps", "net", "clearance", "distance", "pair", "reference")


def _split(value: Any) -> list[str]:
    """A comma string (CLI) or a list of strings (MCP) -> stripped, non-empty names."""
    items = value if isinstance(value, (list, tuple)) else str(value).split(",")
    return [str(item).strip() for item in items if str(item).strip()]


def _need(params: dict[str, Any], key: str, query: str) -> Any:
    if params.get(key) in (None, "", []):
        raise SpatialError(f"{query} needs {key}")
    return params[key]


def answer(result: dict[str, Any], provenance: dict[str, Any], query: str, params: dict[str, Any]) -> tuple[dict[str, Any], int]:
    """One spatial query over loaded geometry -> (value, exit code 0 / EXIT_INDETERMINATE). Shared by the CLI and MCP.

    params keys (CLI dest names): part, layer, margin, net, within, plan_view, kinds, source_nets, target_nets,
    from_pad, to_pad, nets, coupled_within, reference_nets; list values may be comma strings or lists."""
    layers = _split(params["layer"]) if params.get("layer") not in (None, "", []) else None
    if query == "geometry":
        value = {"geometry": provenance, "version": result.get("version"), "counts": result.get("counts"), "truncated": result.get("truncated"),
                 "layer_stack": result.get("layer_stack"), "native_sha256": result.get("native_sha256")}
        reasons = list(result.get("etch_provenance_reasons") or [])
        if result.get("truncated"):
            reasons.append(f"geometry is truncated for {result.get('truncated_kinds') or 'some kinds'}: copper may be missing (raise limit)")
        if provenance.get("not_cached") and not reasons:
            reasons.append(f"geometry not cached: {provenance.get('not_cached')}")
        if reasons:
            value["indeterminate_reasons"] = reasons
        indeterminate = result.get("truncated") or provenance.get("not_cached") or result.get("etch_provenance_reasons")
        value["status"] = "indeterminate" if indeterminate else "complete"
        return value, EXIT_INDETERMINATE if indeterminate else 0
    if query == "under":
        if not layers or len(layers) != 1:
            raise SpatialError("under needs exactly one layer")
        value = under(result, _split(_need(params, "part", query)), layers[0], float(params.get("margin") or 0.0))
    elif query == "gaps":
        kinds = params.get("kinds")
        value = near(result, _need(params, "net", query), float(_need(params, "within", query)), layers,
                     plan_view=bool(params.get("plan_view")), kinds=set(_split(kinds)) if kinds is not None else None)
    elif query == "net":
        value = net_summary(result, _need(params, "net", query))
    elif query == "clearance":
        value = clearance(result, ",".join(_split(_need(params, "source_nets", query))), ",".join(_split(_need(params, "target_nets", query))), layers,
                          design=params.get("design_document"))
    elif query == "distance":
        value = distance(result, _need(params, "from_pad", query), _need(params, "to_pad", query))
    elif query == "pair":
        nets = _split(_need(params, "nets", query))
        if len(nets) != 2:
            raise SpatialError("pair needs exactly two nets A,B")
        within = params.get("coupled_within")
        value = pair(result, nets[0], nets[1], float(within) if within is not None else None, layers)
    elif query == "reference":
        value = reference(result, _need(params, "net", query), ",".join(_split(_need(params, "reference_nets", query))))
    else:
        raise SpatialError(f"unknown spatial query {query!r}; one of {', '.join(QUERIES)}")
    etch_lengths.add_nm(value, result.get("board_unit"))     # H170 point 4: board unit + *_nm next to every *_mm
    value["geometry"] = provenance
    return value, EXIT_INDETERMINATE if value["status"] != "complete" else 0


def run(args: Any, bridge_factory: Callable[[], Any] | None) -> int:
    import sys
    result, provenance = load_geometry(args.source, bridge_factory=bridge_factory, no_cache=getattr(args, "no_cache", False),
                                       log=lambda m: print(m, file=sys.stderr))
    params = dict(vars(args))
    for key in ("margin", "within", "coupled_within"):      # CLI lengths arrive as integer nm (H170); queries take mm
        if params.get(key + "_nm") is not None:
            params[key] = params.pop(key + "_nm") / 1_000_000
    query = getattr(args, "pcb_command", None) or args.command      # `etch pcb gaps` -> "gaps"
    specs = ",".join(str(params.get(key) or "") for key in ("source_nets", "target_nets"))
    if query == "clearance" and any(t.strip().partition(":")[0].lower() in SELECTOR_KINDS for t in specs.split(",")):
        params["design_document"] = load_design(getattr(args, "design", None), args, r_bridge=getattr(args, "r_bridge", None),
                                                rules_path=getattr(args, "rules", None))
    value, code = answer(result, provenance, query, params)
    if query == "geometry":
        value.pop("status", None)
        value.pop("indeterminate_reasons", None)
        print(json.dumps(value, indent=2))
    elif args.json:
        print(json.dumps(value, indent=2))
    else:
        verbose = bool(getattr(args, "verbose", False))
        design = params.get("design_document")
        if value.get("design_warnings") and design is not None:
            from . import etch_warnings
            try:
                from . import etch_daily
                state_dir = etch_daily.load_settings().state_dir
            except (ValueError, OSError):
                state_dir = None
            for line in etch_warnings.compact(value["design_warnings"], scope=design.source.split()[-1],
                                              state_dir=state_dir, verbose=verbose):
                print(line, file=sys.stderr)
        value["warnings"] = _compact_warnings(value, result, verbose=verbose)
        print("\n".join(format_text(value)))
    return code


def load_design(path: str | None, args: Any = None, *, r_bridge: Any = None, rules: Any = None,
                rules_path: str | None = None) -> "Design | None":
    """The design export for island:/class: selectors: a saved export .json, else the snapshot handle (--snapshot /
    ETCH_SNAPSHOT); never contacts the host. None when neither is given. The snapshot's warnings (stale, drift,
    missing libraries) travel in ``Design.warnings``; the caller prints or returns them. ``rules`` (inline
    mapping) wins over ``rules_path``, as in ``etch islands``."""
    from . import etch_islands
    threshold = etch_islands.parse_threshold(r_bridge) if r_bridge not in (None, "") else None
    loaded = etch_islands.load_rules(rules_path) if rules_path else []
    inline = [(str(k), str(v).strip().lower()) for k, v in (rules or {}).items()] if isinstance(rules, dict) else []
    label = ", ".join(x for x in (rules_path, f"{len(inline)} inline" if inline else "") if x) or None
    if path:
        document = json.loads(Path(path).expanduser().read_text(encoding="utf-8"))
        return Design(document, source=f"export {path}", r_bridge=threshold, rules=loaded + inline, rules_label=label)
    from . import etch_daily, etch_snapshot
    handle = etch_snapshot.handle_from(args)
    if not handle:
        return None
    settings = etch_daily.load_settings()
    snapshot = etch_snapshot.open_snapshot(settings, handle)
    read = etch_snapshot.read_export(settings, handle)
    pcbs = {str(row.get("sha256") or "") for row in snapshot.manifest.get("files") or []
            if isinstance(row, dict) and str(row.get("path") or "").lower().endswith(".pcbdoc")}
    return Design(read.document, source=f"snapshot {read.handle}", pcb_sha256=pcbs, r_bridge=threshold,
                  rules=loaded + inline, rules_label=label, warnings=read.warnings)


def _compact_warnings(value: dict[str, Any], result: dict[str, Any], *, verbose: bool, session: Any = None) -> list[str]:
    """Text mode: a long warning already printed for this geometry becomes a short code (etch_warnings)."""
    from . import etch_warnings
    try:
        from . import etch_daily
        state_dir = etch_daily.load_settings().state_dir
    except (ValueError, OSError):
        state_dir = None
    scope = f"geometry:{result.get('native_sha256') or result.get('path') or ''}"
    return etch_warnings.compact(value.get("warnings") or [], scope=scope, state_dir=state_dir, verbose=verbose, prefix="W",
                                 session=session)
