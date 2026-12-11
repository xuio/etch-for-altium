"""Routing channels, congestion and escape feasibility from placement alone (PLACE-AUDIT1B, `etch pcb place-audit`).

Input: the same copper geometry as place_audit (pads, components, keepout regions/fills/tracks, board outline). Tracks
and vias already on the board are ignored: the plan judges the placement, not the routing.

(a) Channels, per signal layer: obstacles = each component's pad envelope on that layer (box over its pad items),
    keepout regions/fills/tracks on that layer or the Keep-Out layer, and the board outline frame. Two obstacles
    facing each other (their spans overlap) with a free gap of at most ``placement.channels.max_width`` and no third
    obstacle inside the gap form a channel. Capacity = tracks that fit at the track width and clearance:
    floor((gap - clearance) / (width + clearance)).
(b) Demand: nets (ground excluded: they drop to a plane) whose pad-to-pad minimum spanning tree (straight lines, plan
    view) crosses the gap rectangle. Overflow = demand - capacity; PLACE_CHANNEL_CONGESTION when > 0.
    Board congestion score = the sum of overflows.
(c) Escape, per IC (U*) whose pad pitch is at most ``placement.escape.fine_pitch_max``: each pin leaves straight out of
    the envelope side it sits on. Top escape when a corridor (track width + 2 clearances wide) is free of other-net
    pads, keepouts and the outline for ``placement.escape.length``; else a via escape when a via (diameter + 2
    clearances) fits before the first blocker; else blocked (PLACE_ESCAPE_BLOCKED per pin). A centre (exposed) pad
    is not judged. PLACE_ESCAPE_VIA once per IC that needs vias.
"""
from __future__ import annotations

import math
from typing import Any

from .etch_spatial import pad_item
from .netgraph import ground_class

PLAN_SCHEMA = "org.etch.placement-plan"
PLAN_VERSION = "1.0.0"
MIN_SPAN_MM = 0.1
KEEPOUT_LAYER = "keep-out layer"


def _box_of(points: list) -> tuple | None:
    pts = [p for p in points if isinstance(p, (list, tuple)) and len(p) >= 2]
    if not pts:
        return None
    return (min(p[0] for p in pts), min(p[1] for p in pts), max(p[0] for p in pts), max(p[1] for p in pts))


def _union(a: tuple | None, b: tuple) -> tuple:
    return b if a is None else (min(a[0], b[0]), min(a[1], b[1]), max(a[2], b[2]), max(a[3], b[3]))


def _contour_points(contours: Any) -> list:
    out: list = []
    for contour in contours or []:
        if isinstance(contour, dict):
            out += contour.get("points_mm") or []
        elif isinstance(contour, list):
            out += contour
    return out


def _signal_layers(geometry: dict[str, Any]) -> list[str]:
    stack = geometry.get("layer_stack") or []
    names = [e.get("name") for e in stack if e.get("name") and (e.get("kind") or "signal") == "signal"]
    return names or ["Top Layer", "Bottom Layer"]


def _keepouts(geometry: dict[str, Any], layer: str) -> list[tuple[str, tuple]]:
    out = []
    for kind in ("regions", "fills", "tracks"):
        for row in geometry.get(kind) or []:
            if not row.get("keepout"):
                continue
            where = str(row.get("layer") or "")
            if where != layer and where.lower() != KEEPOUT_LAYER:
                continue
            if kind == "tracks" and row.get("start_mm") and row.get("end_mm"):
                h = (row.get("width_mm") or 0.0) / 2
                (x1, y1), (x2, y2) = row["start_mm"], row["end_mm"]
                box = (min(x1, x2) - h, min(y1, y2) - h, max(x1, x2) + h, max(y1, y2) + h)
            else:
                box = _box_of(_contour_points(row.get("contours")))
            if box:
                out.append((f"keepout {row.get('unique_id') or len(out) + 1}", box))
    return out


def _outline_frame(geometry: dict[str, Any]) -> list[tuple[str, tuple]]:
    outline = geometry.get("outline") or {}
    box = _box_of(_contour_points(outline.get("contours")))
    if box is None:
        return []
    x0, y0, x1, y1 = box
    return [("outline west", (x0 - 1, y0 - 1, x0, y1 + 1)), ("outline east", (x1, y0 - 1, x1 + 1, y1 + 1)),
            ("outline south", (x0 - 1, y0 - 1, x1 + 1, y0)), ("outline north", (x0 - 1, y1, x1 + 1, y1 + 1))]


def _pad_items(geometry: dict[str, Any], layer: str) -> list[tuple[dict, Any]]:
    out = []
    for p in geometry.get("pads") or []:
        if layer in (p.get("layers") or ["Top Layer"]):
            item = pad_item(p, layer)
            if item is not None:
                out.append((p, item))
    return out


def _overlaps(a: tuple, b: tuple) -> bool:
    return a[0] < b[2] - 1e-9 and b[0] < a[2] - 1e-9 and a[1] < b[3] - 1e-9 and b[1] < a[3] - 1e-9


def _gap_rect(a: tuple, b: tuple, max_width: float) -> tuple[tuple, float, str] | None:
    """(rect, width, axis) of the gap between two facing boxes, or None (diagonal, touching, too wide)."""
    span_x = min(a[2], b[2]) - max(a[0], b[0])
    span_y = min(a[3], b[3]) - max(a[1], b[1])
    if span_x >= MIN_SPAN_MM:
        lo, hi = (a, b) if a[3] <= b[1] else (b, a)
        gap = hi[1] - lo[3]
        if 0 < gap <= max_width + 1e-9:
            return (max(a[0], b[0]), lo[3], min(a[2], b[2]), hi[1]), gap, "y"
    if span_y >= MIN_SPAN_MM:
        lo, hi = (a, b) if a[2] <= b[0] else (b, a)
        gap = hi[0] - lo[2]
        if 0 < gap <= max_width + 1e-9:
            return (lo[2], max(a[1], b[1]), hi[0], min(a[3], b[3])), gap, "x"
    return None


def _seg_hits_rect(p: tuple, q: tuple, r: tuple) -> bool:
    """Liang-Barsky: the segment p-q passes through the open rectangle r."""
    t0, t1 = 0.0, 1.0
    dx, dy = q[0] - p[0], q[1] - p[1]
    for d, lo, hi, start in ((dx, r[0], r[2], p[0]), (dy, r[1], r[3], p[1])):
        if abs(d) < 1e-12:
            if not (lo < start < hi):
                return False
            continue
        a, b = (lo - start) / d, (hi - start) / d
        a, b = min(a, b), max(a, b)
        t0, t1 = max(t0, a), min(t1, b)
        if t0 >= t1:
            return False
    return True


def _mst_edges(points: list[tuple[float, float]]) -> list[tuple[tuple, tuple]]:
    if len(points) < 2:
        return []
    inside, edges = {0}, []
    best = {i: (math.dist(points[0], points[i]), 0) for i in range(1, len(points))}
    while best:
        j = min(best, key=lambda i: best[i][0])
        edges.append((points[best[j][1]], points[j]))
        inside.add(j)
        del best[j]
        for i in best:
            d = math.dist(points[j], points[i])
            if d < best[i][0]:
                best[i] = (d, j)
    return edges


def _net_edges(geometry: dict[str, Any]) -> dict[str, list]:
    by_net: dict[str, list] = {}
    for p in geometry.get("pads") or []:
        net = p.get("net")
        if net and p.get("x_mm") is not None and not ground_class(str(net)):
            pt = (round(p["x_mm"], 4), round(p["y_mm"], 4))
            if pt not in by_net.setdefault(net, []):
                by_net[net].append(pt)
    return {net: _mst_edges(pts) for net, pts in by_net.items()}


def channels(geometry: dict[str, Any], rules: dict[str, float]) -> list[dict[str, Any]]:
    w, c, max_w = rules["track_width_mm"], rules["clearance_mm"], rules["max_channel_width_mm"]
    edges = _net_edges(geometry)
    rows: list[dict[str, Any]] = []
    for layer in _signal_layers(geometry):
        env: dict[str, tuple] = {}
        free: list[tuple[str, tuple]] = []
        for p, item in _pad_items(geometry, layer):
            if not p.get("designator"):
                # A free pad (no component) blocks a gap on its own; one envelope over all of them would span the
                # board and hide every component channel (PLACE-AUDIT1B2 BENCH1).
                free.append((f"free{len(free)}", item.bbox))
                continue
            ref = str(p["designator"])
            env[ref] = _union(env.get(ref), item.bbox)
        obstacles = sorted(env.items()) + _keepouts(geometry, layer) + _outline_frame(geometry)
        for i, (name_a, a) in enumerate(obstacles):
            for name_b, b in obstacles[i + 1:]:
                if name_a.startswith("outline") and name_b.startswith("outline"):
                    continue
                gap = _gap_rect(a, b, max_w)
                if gap is None:
                    continue
                rect, width, axis = gap
                if any(_overlaps(o, rect) for n, o in obstacles + free if n not in (name_a, name_b)):
                    continue
                nets = sorted(net for net, es in edges.items() if any(_seg_hits_rect(p, q, rect) for p, q in es))
                capacity = max(0, math.floor((width - c) / (w + c) + 1e-9))
                rows.append({"id": f"{layer}:{name_a}|{name_b}", "layer": layer, "between": [name_a, name_b],
                             "axis": axis, "rect_mm": [round(v, 3) for v in rect], "width_mm": round(width, 3),
                             "capacity": capacity, "demand": len(nets), "overflow": max(0, len(nets) - capacity),
                             "congestion": None if capacity == 0 else round(len(nets) / capacity, 3), "nets": nets})
    return rows


def _pitch(centres: list[tuple[float, float]]) -> float | None:
    best = None
    for i, a in enumerate(centres):
        for b in centres[i + 1:]:
            d = math.dist(a, b)
            if d > 1e-6 and (best is None or d < best):
                best = d
    return None if best is None else round(best, 3)


def _free_length(edge: float, direction: str, lateral: tuple[float, float], blockers: list[tuple]) -> float:
    """Distance from the pad's outer edge to the first blocker inside the lateral band, along the escape direction."""
    free = math.inf
    for b in blockers:
        if direction in ("west", "east"):
            if b[1] >= lateral[1] or b[3] <= lateral[0]:
                continue
            d = (edge - b[2]) if direction == "west" else (b[0] - edge)
        else:
            if b[0] >= lateral[1] or b[2] <= lateral[0]:
                continue
            d = (edge - b[3]) if direction == "south" else (b[1] - edge)
        lo, hi = (b[0], b[2]) if direction in ("west", "east") else (b[1], b[3])
        if d > -1e-6 or lo < edge - 1e-6 < edge + 1e-6 < hi:  # beyond the edge, or straddling it
            free = min(free, max(0.0, d))
    return free


def escape(geometry: dict[str, Any], rules: dict[str, float]) -> list[dict[str, Any]]:
    w, c, via, length = rules["track_width_mm"], rules["clearance_mm"], rules["via_diameter_mm"], rules["escape_length_mm"]
    rows = []
    layers = _signal_layers(geometry)
    for layer in (layers[0], layers[-1]) if len(layers) > 1 else layers:
        items = _pad_items(geometry, layer)
        blockers_all = [(p, it.bbox) for p, it in items] + [(None, b) for _, b in _keepouts(geometry, layer)] \
            + [(None, b) for _, b in _outline_frame(geometry)]
        ics: dict[str, list] = {}
        for p, it in items:
            if str(p.get("designator") or "").upper().startswith("U"):
                ics.setdefault(p["designator"], []).append((p, it))
        for ref, pins in sorted(ics.items()):
            if len(pins) < 4:
                continue
            pitch = _pitch([(p["x_mm"], p["y_mm"]) for p, _ in pins])
            fine = pitch is not None and pitch <= rules["fine_pitch_max_mm"] + 1e-9
            if not fine:
                continue
            env = None
            for _, it in pins:
                env = _union(env, it.bbox)
            cx, cy = (env[0] + env[2]) / 2, (env[1] + env[3]) / 2
            top, vias, blocked, judged = 0, [], [], 0
            for p, it in sorted(pins, key=lambda t: _pin_key(t[0])):
                b = it.bbox
                if b[0] < cx < b[2] and b[1] < cy < b[3]:
                    continue  # centre / exposed pad
                if not p.get("net"):
                    continue
                judged += 1
                px, py = (b[0] + b[2]) / 2, (b[1] + b[3]) / 2
                side = min((("west", px - env[0]), ("east", env[2] - px), ("south", py - env[1]), ("north", env[3] - py)),
                           key=lambda t: t[1])[0]
                edge = {"west": b[0], "east": b[2], "south": b[1], "north": b[3]}[side]
                mid = py if side in ("west", "east") else px
                others = [bx for q, bx in blockers_all if q is not p and not (q is not None and q.get("net") == p["net"])]
                def free(half: float) -> float:
                    return _free_length(edge, side, (mid - half, mid + half), others)
                name = f"{ref}.{p.get('pin')}"
                if free(w / 2 + c) >= length - 1e-9:
                    top += 1
                elif free(via / 2 + c) >= via + 2 * c - 1e-9:
                    vias.append(name)
                else:
                    blockers = sorted({str(q.get("designator")) + "." + str(q.get("pin")) for q, bx in blockers_all
                                       if q is not None and q is not p and q.get("net") != p["net"]
                                       and _free_length(edge, side, (mid - via / 2 - c, mid + via / 2 + c), [bx]) < via + 2 * c})
                    blocked.append({"pin": name, "side": side, "free_mm": round(free(w / 2 + c), 3), "by": blockers})
            rows.append({"ic": ref, "layer": layer, "pitch_mm": pitch, "fine_pitch": fine, "pins": judged, "top": top,
                         "via": vias, "blocked": [r["pin"] for r in blocked], "blocked_detail": blocked})
    return rows


def _pin_key(pad: dict[str, Any]) -> tuple:
    pin = str(pad.get("pin") or "")
    return (0, int(pin), "") if pin.isdigit() else (1, 0, pin)


def plan(geometry: dict[str, Any], rules: dict[str, float]) -> tuple[dict[str, Any], list[dict[str, Any]]]:
    """(placement-plan, findings)."""
    chans = channels(geometry, rules)
    esc = escape(geometry, rules)
    findings: list[dict[str, Any]] = []
    for row in sorted(chans, key=lambda r: (-r["overflow"], r["id"])):
        if row["overflow"] > 0:
            findings.append({"code": "PLACE_CHANNEL_CONGESTION", "part": "|".join(row["between"]), "layer": row["layer"],
                             "message": f"{row['layer']} channel {row['between'][0]} | {row['between'][1]} "
                                        f"({row['width_mm']} mm): {row['demand']} nets need it, {row['capacity']} fit"})
    for row in esc:
        for b in row["blocked_detail"]:
            findings.append({"code": "PLACE_ESCAPE_BLOCKED", "part": b["pin"], "layer": row["layer"],
                             "message": f"{b['pin']}: no top escape and no via site {b['side']} "
                                        f"({b['free_mm']} mm free{', by ' + ', '.join(b['by']) if b['by'] else ''})"})
        if row["via"]:
            findings.append({"code": "PLACE_ESCAPE_VIA", "part": row["ic"], "layer": row["layer"],
                             "message": f"{row['ic']}: {len(row['via'])} pins need a via to escape ({', '.join(row['via'])})"})
    value = {"schema": PLAN_SCHEMA, "version": PLAN_VERSION, "status": "advisory", "rules": rules,
             "channels": sorted(chans, key=lambda r: (-r["overflow"], -(r["congestion"] or math.inf if r["demand"] else 0), r["id"])),
             "congestion_score": sum(r["overflow"] for r in chans), "escape": esc}
    return value, findings
