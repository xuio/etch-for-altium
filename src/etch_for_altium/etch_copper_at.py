"""`etch pcb copper-at`: is a pad's footprint covered by copper of one net on one layer?

Works only from a saved `pcb.copper.inspect` result (schema org.etch.pcb-copper >= 1.3.0) that includes `pads` and the
poured/area kinds (`polygons`, `regions`, `fills`). No host, no Altium. Point-in-polygon with holes (even-odd per piece)
over the pad's centre, points on its outline and an evenly spaced sample grid inside the pad shape.

Principle: never a confident wrong verdict. Whenever the input could hide copper of the target net (filters, truncation,
missing kinds, unreadable layers/contours, hatched pours, plane layers, unknown pad shapes) the verdict is
`indeterminate` with `indeterminate_reasons`; the measured coverage is still reported for orientation.
"""
from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any, Iterable

Point = tuple[float, float]
GRID = 15  # samples per axis; covered_percent is the share of grid samples inside the pad shape that hit copper
OUTLINE_SAMPLES = 16  # points on a round/obround pad's outline (1 % inset)
AREA_KINDS = ("polygons", "regions", "fills")
# Unavailable fields (top-level histogram keys) that can hide copper of any net: the row's layer, net, kind/keepout or copper is unknown.
HIDING_FIELDS = {"layer", "net", "keepout", "region_kind", "in_polygon", "poured", "contours", "contour.point.x", "contour.point.y",
                 "fill.corner.x", "fill.corner.y", "copper"}
VERDICT_RANK = {"indeterminate": 0, "none": 1, "partial": 2, "solid": 3}
METHOD = (f"even-odd point-in-polygon per piece (inside an outer contour, not inside a hole) over the centre, points on the pad outline "
          f"(rectangular: 4 corners + 4 edge midpoints; round/obround: {OUTLINE_SAMPLES} points on the circle/stadium; 1 % inset) and a "
          f"{GRID}x{GRID} grid inside the pad shape; pad copper centre = hole position + offset_mm rotated with the pad; layer_overrides "
          f"give the shape/size on that layer; rounded-rectangular/octagonal pads are bracketed between the inscribed stadium and the "
          f"bounding box (corner radius/chamfer not read) and are indeterminate when the two disagree; copper = polygon pieces + copper "
          f"regions + copper fills of the net on the layer; pads/vias/tracks of the net are not counted; coverage, not connectivity "
          f"(thermal reliefs read partial, spokes too; a covered pad is not proven connected); exact edge test: a target-copper "
          f"contour edge that crosses the pad and separates covered from uncovered copper anywhere inside it (each edge split at "
          f"its crossings with the other target edges, every sub-segment tested) makes a sampled solid partial, any target "
          f"edge inside the pad makes a sampled none partial (holes/slits smaller than the grid); a simplified contour edge within its "
          f"simplification tolerance of the pad makes it indeterminate; tolerance: the outline points and the edge test use the "
          f"pad shape inset to 99 %, so an uncovered strip narrower than 0.5 % of the pad size along a pad edge is not seen; "
          f"several pads of one name: indeterminate if any is, partial when they differ")


def load_result(path: str | Path) -> dict[str, Any]:
    text = Path(path).read_text(encoding="utf-8")
    start = text.find("{")  # tolerate `etch call` progress lines before the JSON document
    document = json.loads(text[start:] if start > 0 else text)
    result = document.get("result", document) if isinstance(document, dict) else document
    if not isinstance(result, dict) or result.get("schema") != "org.etch.pcb-copper":
        raise ValueError("input is not a pcb.copper.inspect result (schema org.etch.pcb-copper)")
    return result


def _inside_ring(point: Point, ring: list[list[float]]) -> bool:
    x, y = point
    inside = False
    n = len(ring)
    for i in range(n):
        x1, y1 = ring[i]
        x2, y2 = ring[(i + 1) % n]
        if (y1 > y) != (y2 > y) and x < (x2 - x1) * (y - y1) / (y2 - y1) + x1:
            inside = not inside
    return inside


def inside_piece(point: Point, contours: Iterable[dict[str, Any]]) -> bool:
    """Inside any outer contour of the piece and inside none of its holes."""
    outer = hole = False
    for contour in contours:
        ring = [p for p in contour.get("points_mm") or [] if p and p[0] is not None and p[1] is not None]
        if len(ring) < 3 or not _inside_ring(point, ring):
            continue
        if contour.get("hole"):
            hole = True
        else:
            outer = True
    return outer and not hole


def _ring(contour: dict[str, Any]) -> list[Point]:
    return [(float(p[0]), float(p[1])) for p in contour.get("points_mm") or [] if p and len(p) >= 2 and p[0] is not None and p[1] is not None]


def _bbox(points: Iterable[Point]) -> tuple[float, float, float, float] | None:
    points = list(points)
    if not points:
        return None
    xs, ys = [q[0] for q in points], [q[1] for q in points]
    return (min(xs), min(ys), max(xs), max(ys))


def _boxes_meet(a: tuple[float, float, float, float] | None, b: tuple[float, float, float, float] | None, margin: float = 0.0) -> bool:
    return (a is not None and b is not None and a[0] - margin <= b[2] and b[0] - margin <= a[2]
            and a[1] - margin <= b[3] and b[1] - margin <= a[3])


def _index(piece: dict[str, Any]) -> dict[str, Any]:
    """Bounding box of the piece's outer contours (point-in-piece prefilter) and per-ring boxes for the edge tests."""
    rings = []
    for contour in piece["contours"]:
        ring = _ring(contour)
        if len(ring) >= 3:
            rings.append({"points": ring, "hole": bool(contour.get("hole")), "bbox": _bbox(ring),
                          "tolerance_mm": float(contour.get("simplify_tolerance_mm") or 0.0)})
    piece["rings"] = rings
    piece["bbox"] = _bbox(q for ring in rings if not ring["hole"] for q in ring["points"])
    return piece


def piece_hit(point: Point, piece: dict[str, Any]) -> bool:
    """inside_piece with the bounding-box prefilter of an indexed piece."""
    box = piece.get("bbox")
    if box is None or not (box[0] <= point[0] <= box[2] and box[1] <= point[1] <= box[3]):
        return False
    return inside_piece(point, piece["contours"])


def copper_pieces(result: dict[str, Any], layer: str) -> list[dict[str, Any]]:
    """Every copper piece on `layer`: poured polygon pieces, copper regions, copper fills (keepouts/non-copper kinds left out),
    indexed (bbox, rings)."""
    pieces: list[dict[str, Any]] = []
    for polygon in result.get("polygons") or []:
        if (polygon.get("layer") or "").lower() != layer.lower():
            continue
        for piece in polygon.get("pieces") or []:
            pieces.append({"kind": "polygon", "id": polygon.get("name"), "net": polygon.get("net"), "pour_state": polygon.get("pour_state"),
                           "contours": piece.get("contours") or []})
    for kind in ("regions", "fills"):
        for row in result.get(kind) or []:
            if row.get("copper") and (row.get("layer") or "").lower() == layer.lower():
                pieces.append({"kind": row.get("kind"), "id": row.get("unique_id"), "net": row.get("net"), "contours": row.get("contours") or []})
    return [_index(piece) for piece in pieces]


def pad_geometry(pad: dict[str, Any], layer: str) -> dict[str, Any]:
    """Shape, size and copper offset of the pad on `layer` (layer_overrides win over the primary layer)."""
    geometry = {"shape": pad.get("shape"), "size_mm": pad.get("size_mm"), "offset_mm": pad.get("offset_mm") or [0.0, 0.0]}
    for override in pad.get("layer_overrides") or []:
        if (override.get("layer") or "").lower() == layer.lower():
            geometry = {"shape": override.get("shape"), "size_mm": override.get("size_mm"), "offset_mm": override.get("offset_mm") or [0.0, 0.0],
                        "from_layer_override": True}
    return geometry


def _stadium_inside(u: float, v: float, sx: float, sy: float) -> bool:
    if sx >= sy:
        a, r, along, across = (sx - sy) / 2, sy / 2, u, v
    else:
        a, r, along, across = (sy - sx) / 2, sx / 2, v, u
    d = max(abs(along) - a, 0.0)
    return d * d + across * across <= r * r + 1e-12


def _stadium_outline(sx: float, sy: float, inset: float) -> list[Point]:
    long_, short = max(sx, sy), min(sx, sy)
    a, r = (long_ - short) / 2, short / 2 * inset
    points: list[Point] = []
    for i in range(OUTLINE_SAMPLES):
        t = 2 * math.pi * i / OUTLINE_SAMPLES
        along = r * math.cos(t) + (a if math.cos(t) >= 0 else -a) * inset
        across = r * math.sin(t)
        points.append((along, across) if sx >= sy else (across, along))
    return points


def shape_points(centre: Point, rotation_deg: float, sx: float, sy: float, kind: str) -> tuple[list[Point], list[Point]]:
    """(outline points, grid samples) of a `box` or `stadium` (circle when sx == sy) pad shape, in board mm."""
    angle = math.radians(rotation_deg or 0.0)
    cos, sin = math.cos(angle), math.sin(angle)

    def place(dx: float, dy: float) -> Point:
        return (centre[0] + dx * cos - dy * sin, centre[1] + dx * sin + dy * cos)

    inset = 0.99  # outline points sit 1 % inside so a pad edge that coincides with a pour edge is not decided by rounding
    if kind == "stadium":
        outline = [place(u, v) for u, v in _stadium_outline(sx, sy, inset)]
    else:
        hx, hy = sx / 2 * inset, sy / 2 * inset
        outline = [place(ix * hx, iy * hy) for ix, iy in ((-1, -1), (1, -1), (1, 1), (-1, 1), (0, -1), (1, 0), (0, 1), (-1, 0))]
    samples = []
    for i in range(GRID):
        for j in range(GRID):
            u = (-1 + (2 * i + 1) / GRID) * sx / 2
            v = (-1 + (2 * j + 1) / GRID) * sy / 2
            if kind == "stadium" and not _stadium_inside(u, v, sx, sy):
                continue
            samples.append(place(u, v))
    return outline, samples


def pad_polygon(centre: Point, rotation_deg: float, sx: float, sy: float, kind: str, inset: float = 0.99) -> list[Point]:
    """Convex polygon of the pad shape in board mm (box: 4 corners; stadium: 32 points), `inset` of the size."""
    angle = math.radians(rotation_deg or 0.0)
    cos, sin = math.cos(angle), math.sin(angle)
    if kind == "stadium":
        long_, short = max(sx, sy), min(sx, sy)
        a, r = (long_ - short) / 2 * inset, short / 2 * inset
        local = []
        for i in range(32):
            t = 2 * math.pi * (i + 0.5) / 32
            along = r * math.cos(t) + (a if math.cos(t) >= 0 else -a)
            local.append((along, r * math.sin(t)) if sx >= sy else (r * math.sin(t), along))
    else:
        hx, hy = sx / 2 * inset, sy / 2 * inset
        local = [(-hx, -hy), (hx, -hy), (hx, hy), (-hx, hy)]
    return [(centre[0] + u * cos - v * sin, centre[1] + u * sin + v * cos) for u, v in local]


def _clip(p: Point, q: Point, poly: list[Point]) -> tuple[float, float] | None:
    """Cyrus-Beck: the parameter interval of segment p->q inside the convex polygon, None when it misses the interior."""
    area = sum(poly[i][0] * poly[(i + 1) % len(poly)][1] - poly[(i + 1) % len(poly)][0] * poly[i][1] for i in range(len(poly)))
    sign = 1.0 if area > 0 else -1.0
    dx, dy = q[0] - p[0], q[1] - p[1]
    t0, t1 = 0.0, 1.0
    for i in range(len(poly)):
        a, b = poly[i], poly[(i + 1) % len(poly)]
        ex, ey = b[0] - a[0], b[1] - a[1]
        f0 = sign * (ex * (p[1] - a[1]) - ey * (p[0] - a[0]))
        fd = sign * (ex * dy - ey * dx)
        if abs(fd) < 1e-18:
            if f0 <= 0:
                return None
            continue
        t = -f0 / fd
        if fd > 0:
            t0 = max(t0, t)
        else:
            t1 = min(t1, t)
        if t1 - t0 <= 1e-12:
            return None
    return t0, t1


def _point_segment(p: Point, a: Point, b: Point) -> float:
    dx, dy = b[0] - a[0], b[1] - a[1]
    length = dx * dx + dy * dy
    t = 0.0 if length == 0 else max(0.0, min(1.0, ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / length))
    return math.hypot(p[0] - a[0] - t * dx, p[1] - a[1] - t * dy)


def _segment_polygon_distance(p: Point, q: Point, poly: list[Point]) -> float:
    if _clip(p, q, poly) is not None:
        return 0.0
    edges = [(poly[i], poly[(i + 1) % len(poly)]) for i in range(len(poly))]
    return min(min(_point_segment(p, a, b), _point_segment(q, a, b), _point_segment(a, p, q), _point_segment(b, p, q)) for a, b in edges)


def _segments(pieces: list[dict[str, Any]], poly: list[Point], margin: float = 0.0):
    """(piece, ring, a, b) for every ring edge whose ring bounding box meets the polygon's (bbox prefilter)."""
    box = _bbox(poly)
    for piece in pieces:
        for ring in piece.get("rings") or []:
            if not _boxes_meet(ring["bbox"], box, margin + ring["tolerance_mm"]):
                continue
            points = ring["points"]
            for i in range(len(points)):
                yield piece, ring, points[i], points[(i + 1) % len(points)]


def _crossings(a: Point, b: Point, c: Point, d: Point) -> list[float]:
    """Parameters t in (0, 1) along a->b where segment c->d meets it (both ends of a collinear overlap)."""
    rx, ry, sx, sy = b[0] - a[0], b[1] - a[1], d[0] - c[0], d[1] - c[1]
    denom = rx * sy - ry * sx
    qx, qy = c[0] - a[0], c[1] - a[1]
    rr = rx * rx + ry * ry
    if rr == 0:
        return []
    if abs(denom) <= 1e-12 * rr:
        if abs(qx * ry - qy * rx) > 1e-12 * rr:
            return []                                           # parallel, apart
        ts = [(qx * rx + qy * ry) / rr, ((d[0] - a[0]) * rx + (d[1] - a[1]) * ry) / rr]
    else:
        u = (qx * ry - qy * rx) / denom
        if not -1e-12 <= u <= 1 + 1e-12:
            return []
        ts = [(qx * sy - qy * sx) / denom]
    return [t for t in ts if 0.0 < t < 1.0]


def edge_inside(poly: list[Point], pieces: list[dict[str, Any]], hit, *, boundary_only: bool) -> bool:
    """True when a contour edge of `pieces` passes through the polygon's interior. With `boundary_only` only an edge whose two
    sides differ in coverage somewhere inside the polygon counts (an edge between two overlapping pieces of the net is not a
    boundary). Each clipped edge is split at its crossings with the other clipped edges (coverage can only change there) and
    every sub-segment is tested at its midpoint."""
    eps = 1e-4
    clipped = []
    for _piece, _ring, a, b in _segments(pieces, poly):
        span = _clip(a, b, poly)
        if span is None:
            continue
        if not boundary_only:
            return True
        clipped.append((a, b, span))
    for i, (a, b, (t0, t1)) in enumerate(clipped):
        cuts = {t0, t1}
        for j, (c, d, _span) in enumerate(clipped):
            if j != i:
                cuts.update(t for t in _crossings(a, b, c, d) if t0 < t < t1)
        dx, dy = b[0] - a[0], b[1] - a[1]
        length = math.hypot(dx, dy) or 1.0
        nx, ny = -dy / length * eps, dx / length * eps
        ts = sorted(cuts)
        for lo, hi in zip(ts, ts[1:]):
            t = (lo + hi) / 2
            mid = (a[0] + t * dx, a[1] + t * dy)
            if bool(hit((mid[0] + nx, mid[1] + ny))) != bool(hit((mid[0] - nx, mid[1] - ny))):
                return True
    return False


def simplified_edge_near(poly: list[Point], pieces: list[dict[str, Any]]) -> float | None:
    """The tolerance of a simplified contour edge lying within its own simplification tolerance of the polygon, else None."""
    for _piece, ring, a, b in _segments(pieces, poly):
        tolerance = ring["tolerance_mm"]
        if tolerance > 0 and _segment_polygon_distance(a, b, poly) <= tolerance:
            return tolerance
    return None


def _measure(centre: Point, outline: list[Point], samples: list[Point], hit, poly: list[Point] | None = None,
             pieces: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    covered = sum(1 for s in samples if hit(s))
    outline_hits = [bool(hit(p)) for p in outline]
    centre_hit = bool(hit(centre))
    percent = round(100.0 * covered / len(samples), 1) if samples else 0.0
    if samples and covered == len(samples) and all(outline_hits) and centre_hit:
        verdict = "solid"
    elif covered == 0 and not any(outline_hits) and not centre_hit:
        verdict = "none"
    else:
        verdict = "partial"
    edge = False
    if poly is not None and pieces and verdict in ("solid", "none"):
        # Exact edge test: a hole/slit/sliver smaller than the grid spacing is caught by its edges.
        edge = edge_inside(poly, pieces, hit, boundary_only=verdict == "solid")
        if edge:
            verdict = "partial"
    row = {"verdict": verdict, "covered_percent": percent, "samples": len(samples), "centre_covered": centre_hit, "outline_covered": outline_hits}
    if edge:
        row["edge_inside_pad"] = True
    return row


def _input_reasons(result: dict[str, Any], layer: str, net: str) -> tuple[list[str], list[str]]:
    """Reasons the input could hide target-net copper on `layer` (indeterminate), and plain warnings."""
    reasons: list[str] = []
    warnings: list[str] = []
    filt = result.get("filter") or {}
    include = filt.get("include") or []
    for kind in AREA_KINDS:
        if kind not in include:
            reasons.append(f"result does not include {kind}: copper of that kind is not seen")
    truncated = [k for k in result.get("truncated_kinds") or [] if k in AREA_KINDS]
    if truncated:
        reasons.append(f"result is truncated for {truncated}: copper may be missing (raise limit or narrow region_mm)")
    if filt.get("designators"):
        reasons.append("result was filtered by designators: polygons and free regions/fills never match a designator filter, so pours are dropped")
    if filt.get("nets") and net not in filt["nets"]:
        reasons.append(f"result was filtered by nets {filt['nets']} without {net!r}: its copper is not in the result")
    elif filt.get("nets"):
        warnings.append("result was filtered by nets: other_nets_at_pad_points only knows the filtered nets")
    if filt.get("layers") and layer.lower() not in {name.lower() for name in filt["layers"]}:
        reasons.append(f"result was filtered by layers {filt['layers']} without {layer!r}")
    stack = {(entry.get("name") or "").lower(): entry.get("kind") for entry in result.get("layer_stack") or []}
    if stack.get(layer.lower()) == "plane":
        reasons.append(f"{layer!r} is a plane layer (negative): plane copper is everything not voided, which this result does not describe")
    elif layer.lower() not in stack:
        reasons.append(f"{layer!r} is not a copper layer of this board (layer_stack: {[entry.get('name') for entry in result.get('layer_stack') or []]})")
    counts = result.get("counts") or {}
    for kind in ("regions", "fills"):
        if (counts.get(f"{kind}_skipped") or {}).get("layer_unavailable"):
            reasons.append(f"{counts[f'{kind}_skipped']['layer_unavailable']} {kind} have an unreadable layer and were not returned")
    hiding = sorted(key for key, value in (result.get("unavailable_fields") or {}).items()
                    if value and "." in key and key.split(".")[0] in AREA_KINDS and key.split(".", 1)[1] in HIDING_FIELDS)
    if hiding:
        reasons.append(f"copper rows with unreadable layer/net/kind/contours: {hiding}")
    topology = (result.get("simplification") or {}).get("topology_violations")
    if topology:
        reasons.append(f"contour simplification broke {topology} hole(s) (topology_violation); rerun without simplify_mm/max_contour_points")
    elif (result.get("simplification") or {}).get("applied"):
        warnings.append("contours were simplified (see simplification); coverage near edges is approximate")
    for polygon in result.get("polygons") or []:
        if (polygon.get("layer") or "").lower() != layer.lower() or (polygon.get("net") or "") != net:
            continue
        strokes = sum(int((polygon.get("child_counts") or {}).get(k) or 0) for k in ("tracks", "arcs"))
        broken = [u.get("field") for u in polygon.get("unavailable") or [] if (u.get("field") or "").split(".")[0] in {"poured", "contours", "pieces"}
                  and u.get("field") != "poured.strokes"]
        if strokes:
            reasons.append(f"polygon {polygon.get('name')} ({net} on {layer}) is hatched: {strokes} poured tracks/arcs are not in the contours")
        if broken:
            reasons.append(f"polygon {polygon.get('name')} ({net} on {layer}) has unavailable poured copper/contours: {broken}")
        if polygon.get("pour_state") not in ("poured", "shelved"):
            warnings.append(f"polygon {polygon.get('name')} on {layer} is {polygon.get('pour_state')}: copper as last poured ({polygon.get('pour_state_note')})")
    for kind in ("regions", "fills"):
        for row in result.get(kind) or []:
            if row.get("copper") and (row.get("layer") or "").lower() == layer.lower() and (row.get("net") or "") == net and row.get("unavailable"):
                fields = [u.get("field") for u in row["unavailable"]]
                if any((f or "").split(".")[0] in {"contours", "contour", "fill"} for f in fields):
                    reasons.append(f"{row.get('kind')} {row.get('unique_id')} ({net} on {layer}) has unavailable contours: {fields}")
    if result.get("unavailable_fields") and not hiding:
        warnings.append(f"result reports unavailable fields: {result['unavailable_fields']}")
    return reasons, warnings


def _version(result: dict[str, Any]) -> tuple[int, ...]:
    try:
        return tuple(int(part) for part in str(result.get("version") or "0").split("."))
    except ValueError:
        return (0,)


def _pad_reasons(pad: dict[str, Any], layer: str, geometry: dict[str, Any], result: dict[str, Any],
                 project: bool = False) -> tuple[list[str], list[str]]:
    reasons: list[str] = []
    warnings: list[str] = []
    lower = layer.lower()
    names = lambda key: {(name or "").lower() for name in pad.get(key) or []}  # noqa: E731
    if lower in names("no_copper_layers"):
        reasons.append(f"pad has no copper on {layer} (removed unused pad or zero size): nothing to cover")
    elif lower in names("unknown_copper_layers"):
        reasons.append(f"pad copper on {layer} is unknown (removed-pad/size getter failed)")
    elif lower in names("plane_layers"):
        reasons.append(f"{layer} is a plane layer the pad's hole passes; connection is plane/rule state, not coverage")
    elif lower not in names("layers"):
        if pad.get("side") == "multilayer" or pad.get("hole"):
            reasons.append(f"{layer} is not one of the through-hole pad's copper layers {pad.get('layers')}")
        elif project:
            warnings.append(f"pad copper is on {pad.get('layers')}, not {layer}: its footprint is projected onto {layer} (copper under the pad, e.g. a reference plane)")
        else:
            reasons.append(f"pad copper is on {pad.get('layers')}, not {layer}: pass --project (project=true) to evaluate the copper "
                           f"under its footprint on {layer} (e.g. a reference plane)")
    size, offset = geometry.get("size_mm"), geometry.get("offset_mm")
    if (pad.get("x_mm") is None or pad.get("y_mm") is None or not isinstance(size, (list, tuple)) or len(size) != 2
            or any(v is None for v in size) or not isinstance(offset, (list, tuple)) or len(offset) != 2 or any(v is None for v in offset)):
        reasons.append(f"pad has no position or size on {layer}: {pad.get('unavailable')}")
    if geometry.get("shape") not in {"rectangular", "rounded", "round", "rounded-rectangular", "octagonal"}:
        reasons.append(f"pad shape {geometry.get('shape')!r} on {layer} is not sampled (custom/unknown outline)")
    offsets = [u.get("field") for u in pad.get("unavailable") or [] if (u.get("field") or "").startswith("offset")]
    if offsets:
        reasons.append(f"pad offset-from-hole unreadable: {offsets}")
    elif pad.get("hole") and _version(result) < (1, 4, 0):
        warnings.append("through-hole pad: this result (< 1.4.0) has no offset_mm; copper is assumed centred on the hole")
    return reasons, warnings


def _evaluate_pad(pad: dict[str, Any], layer: str, hit, pieces: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    geometry = pad_geometry(pad, layer)
    sx, sy = geometry["size_mm"]
    rotation = pad.get("rotation_deg") or 0.0
    ox, oy = geometry["offset_mm"]
    angle = math.radians(rotation)
    centre = (pad["x_mm"] + ox * math.cos(angle) - oy * math.sin(angle), pad["y_mm"] + ox * math.sin(angle) + oy * math.cos(angle))
    shape = geometry["shape"]
    if shape in {"rounded", "round"}:
        kind = "stadium"
        outline, samples = shape_points(centre, rotation, sx, sy, "stadium")
        row = _measure(centre, outline, samples, hit, pad_polygon(centre, rotation, sx, sy, "stadium"), pieces)
    elif shape == "rectangular":
        kind = "box"
        outline, samples = shape_points(centre, rotation, sx, sy, "box")
        row = _measure(centre, outline, samples, hit, pad_polygon(centre, rotation, sx, sy, "box"), pieces)
    else:
        # True outline lies between the inscribed stadium and the bounding box.
        kind = "box"
        box = _measure(centre, *shape_points(centre, rotation, sx, sy, "box"), hit, pad_polygon(centre, rotation, sx, sy, "box"), pieces)
        inner = _measure(centre, *shape_points(centre, rotation, sx, sy, "stadium"), hit,
                         pad_polygon(centre, rotation, sx, sy, "stadium"), pieces)
        row = dict(box)
        if box["verdict"] in ("solid", "none") or inner["verdict"] == "partial":
            row["verdict"] = box["verdict"] if box["verdict"] in ("solid", "none") else "partial"
        else:
            row["verdict"] = "indeterminate"
            row["shape_bracket"] = {"bounding_box": box["verdict"], "inscribed_stadium": inner["verdict"]}
        outline = shape_points(centre, rotation, sx, sy, "box")[0]
    row.update({"centre_mm": [round(centre[0], 6), round(centre[1], 6)], "shape": shape, "size_mm": [sx, sy], "rotation_deg": rotation,
                "offset_mm": [ox, oy], "outline_points": len(outline)})
    if geometry.get("from_layer_override"):
        row["from_layer_override"] = True
    tolerance = simplified_edge_near(pad_polygon(centre, rotation, sx, sy, kind, inset=1.0), pieces or [])
    if tolerance is not None:
        row["simplified_edge_within_mm"] = tolerance
    return row


#: Copper kinds copper-at never counts; reported in every answer's `scope`.
NOT_COUNTED = ["tracks", "arcs", "pads", "vias"]


def _known_nets(result: dict[str, Any]) -> set[str]:
    nets = {str(row.get("net")) for kind in ("pads", "polygons", "regions", "fills") for row in result.get(kind) or [] if row.get("net")}
    return nets | {str(name) for name in (result.get("filter") or {}).get("nets") or []}


def _verdict_of(rows: list[dict[str, Any]]) -> str:
    """One verdict for several pads of one name: indeterminate if any is, the common verdict when they agree, else partial."""
    verdicts = {row["verdict"] for row in rows}
    if "indeterminate" in verdicts:
        return "indeterminate"
    return verdicts.pop() if len(verdicts) == 1 else "partial"


def copper_at(result: dict[str, Any], pad_ref: str, layer: str, net: str, *, project: bool = False) -> dict[str, Any]:
    from .etch_design import split_pin
    designator, pin = split_pin(pad_ref)
    if not designator or not pin:
        raise ValueError("pad must be DESIGNATOR-PIN, e.g. U500-21 (U500.21 works too)")
    include = (result.get("filter") or {}).get("include", [])
    if "pads" not in include:
        raise ValueError("the result has no pads; call pcb.copper.inspect with include containing pads")
    pads = [p for p in result.get("pads") or [] if p.get("designator") == designator and p.get("pin") == pin]
    if not pads:
        raise ValueError(f"pad {pad_ref} not in the result (check designators/region_mm filters and truncation)")
    known = _known_nets(result)
    if net not in known:
        folded = sorted(name for name in known if name.lower() == net.lower())
        if folded:
            raise ValueError(f"net {net!r} is not in the result; net names are case-sensitive: did you mean {folded[0]!r}?")
    reasons, warnings = _input_reasons(result, layer, net)
    if net not in known:
        reasons.append(f"net {net!r} is not in the result (no pad, polygon, region or fill has it): an unknown net or one the "
                       "result does not show; 'no copper' cannot be told")
    region = (result.get("filter") or {}).get("region_mm")
    pieces = copper_pieces(result, layer)
    target = [p for p in pieces if (p.get("net") or "") == net]
    net_on_layer = bool(target) or any((p.get("layer") or "").lower() == layer.lower() and (p.get("net") or "") == net for p in result.get("polygons") or [])
    if not net_on_layer and net in known:
        warnings.append(f"net {net!r} has no polygon, copper region or copper fill on {layer!r} in this result")
    for polygon in result.get("polygons") or []:
        if ((polygon.get("layer") or "").lower() == layer.lower() and (polygon.get("net") or "") == net
                and polygon.get("pour_state") == "shelved"):
            warnings.append(f"polygon {polygon.get('name')} ({net} on {layer}) is shelved: it has no copper now and is not counted "
                            "(unshelve and repour to count it)")
    if not pieces:
        warnings.append(f"no copper pieces at all on layer {layer!r}")

    def hits(point: Point, group: list[dict[str, Any]]) -> list[dict[str, Any]]:
        return [p for p in group if piece_hit(point, p)]

    rows = []
    for pad in pads:
        geometry = pad_geometry(pad, layer)
        pad_reasons, pad_warnings = _pad_reasons(pad, layer, geometry, result, project)
        row: dict[str, Any] = {"unique_id": pad.get("unique_id"), "pad_net": pad.get("net"), "pad_layers": pad.get("layers"),
                               "projected": layer.lower() not in {(name or "").lower() for name in pad.get("layers") or []}}
        if not any("no position or size" in r or "not sampled" in r for r in pad_reasons):
            measured = _evaluate_pad(pad, layer, lambda point: hits(point, target), target)
            row.update(measured)
            if measured.get("simplified_edge_within_mm") is not None:
                pad_reasons.append(f"a simplified contour edge of {net} copper lies within its simplification tolerance "
                                   f"({measured['simplified_edge_within_mm']} mm) of the pad: rerun without simplify_mm/max_contour_points")
            if measured.get("shape_bracket"):
                pad_reasons.append(f"pad shape {measured['shape']!r}: corner radius/chamfer not read and the bracket disagrees "
                                   f"(bounding box {measured['shape_bracket']['bounding_box']}, inscribed stadium {measured['shape_bracket']['inscribed_stadium']})")
            if region:
                half = math.hypot(*measured["size_mm"]) / 2
                cx, cy = measured["centre_mm"]
                if cx - half < region[0] or cy - half < region[1] or cx + half > region[2] or cy + half > region[3]:
                    pad_reasons.append(f"pad extends beyond region_mm {region}: copper outside the region may be missing")
            points = [tuple(measured["centre_mm"]), *shape_points(tuple(measured["centre_mm"]), measured["rotation_deg"], *measured["size_mm"], "box")[0]]
            row["covering"] = sorted({(p["kind"], p["id"]) for s in points for p in hits(s, target)}, key=lambda item: (item[0] or "", str(item[1])))
            row["covering"] = [{"kind": k, "id": i} for k, i in row["covering"]]
            row["other_nets_at_pad_points"] = sorted({(p.get("net") or "<no net>") for s in points for p in hits(s, pieces) if (p.get("net") or "") != net})
        else:
            row.update({"verdict": "indeterminate", "covered_percent": None})
        if pad_reasons:
            row["verdict"] = "indeterminate"
        row["indeterminate_reasons"] = pad_reasons
        warnings.extend(pad_warnings)
        rows.append(row)
    if len(pads) > 1:
        warnings.append(f"{len(pads)} pads named {pad_ref} (e.g. a split or duplicated pad): each is reported under pads; verdict is "
                        "indeterminate if any is, partial when they differ")
    worst = min(rows, key=lambda r: VERDICT_RANK[r["verdict"]])
    verdict = "indeterminate" if reasons else _verdict_of(rows)
    value = {
        "pad": pad_ref, "layer": layer, "net": net, "frame": result.get("frame"),
        "verdict": verdict,
        "indeterminate_reasons": reasons + [f"{r['unique_id']}: {reason}" for r in rows for reason in r["indeterminate_reasons"]],
        **{key: worst.get(key) for key in ("pad_net", "pad_layers", "projected", "centre_mm", "shape", "size_mm", "rotation_deg", "offset_mm", "covered_percent",
                                            "samples", "centre_covered", "outline_covered", "covering", "other_nets_at_pad_points")},
        "method": METHOD,
        "scope": {"counted": [kind for kind in AREA_KINDS if kind in include], "not_counted": NOT_COUNTED,
                  "tracks_in_result": "tracks" in include, "projected": project,
                  "note": "only polygon pieces, copper regions and copper fills of the net count; a pad reached only by "
                          "tracks/arcs/pads/vias reads none"},
        "warnings": list(dict.fromkeys(warnings)),
    }
    if len(rows) > 1:
        value["pads"] = rows
    return value


def main(args: Any) -> int:
    result = load_result(args.input)
    value = copper_at(result, args.pad, args.layer, args.net, project=bool(getattr(args, "project", False)))
    print(json.dumps(value, indent=2))
    return 0
