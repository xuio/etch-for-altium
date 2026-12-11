"""Routing paths for a caller that routes itself: etch does not route; it checks and expands paths the caller chooses.

The caller (an LLM or a script) sends many paths per batch. Each path names a net, a layer, waypoints (board
millimetres or ``DESIGNATOR.PIN`` pad references, snapped to the pad centre), via markers and a routing style. etch only
expands the geometry the way Altium's interactive router lays it out for that style:

* corner styles: ``any`` (Any Angle), ``45`` (45 Degree), ``45-arc`` (45 Degree With Arc), ``90`` (90 Degree),
  ``90-arc`` (90 Degree With Arc) and ``rounded`` (any angle with arc corners). ``arc_radius_mm`` is the arc size of the
  arc styles; ``miter_mm`` cuts every corner of the non-arc styles with a 45-degree chamfer of that leg length;
  ``bend`` picks which leg comes first between two waypoints (45: ``straight-first``/``diagonal-first``,
  90: ``x-first``/``y-first``);
* differential pair (``pair: {p, n}``): two paths from one centreline at the pair rule's gap and width;
* multi-route / bus (``bus: {nets, pitch_mm}``): N parallel paths at one pitch from one centreline;
* escape (``escape: {pad, dir, length_mm}``): one pad's stub in the direction the caller gives, ending in a via.

Widths and vias default to the dominant rules Altium applies to the net (``pcb.routing.context``). ``plan`` builds the
tracks, arcs and vias, checks them read-only with Altium's scoped clearance rules against the board and against each
other (``pcb.routing.paths.check``) and returns only the violations; nothing is written. ``apply`` is bound to the plan's
hash and the board's hash and writes through ``pcb.routing.topology.apply`` under the batch's own managed prefix, so a
re-planned batch replaces only that batch.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
from pathlib import Path
from typing import Any, Callable

PLAN_SCHEMA = "org.etch.pcb-routing-paths-plan"
PLAN_VERSION = "1.0.0"
NM = 1_000_000
STYLES = ("any", "45", "45-arc", "90", "90-arc", "rounded")
ARC_STYLES = {"45-arc", "90-arc", "rounded"}
BENDS = {"45": ("straight-first", "diagonal-first"), "45-arc": ("straight-first", "diagonal-first"),
         "90": ("x-first", "y-first"), "90-arc": ("x-first", "y-first")}
DIRECTIONS = {"E": 0, "NE": 45, "N": 90, "NW": 135, "W": 180, "SW": 225, "S": 270, "SE": 315}
PATH_FIELDS = {"id", "net", "layer", "style", "bend", "arc_radius_mm", "miter_mm", "width_mm", "via", "points", "pair",
               "bus", "escape", "start_pads", "end_pads"}
SPEC_FIELDS = {"batch", "defaults", "paths"}
EPS = 1e-9


class RouteError(ValueError):
    """A path the planner refuses (bad field, unknown pad, geometry that cannot be expanded)."""


# ----------------------------------------------------------------------------------------------- geometry

Point = tuple[float, float]


def _sub(a: Point, b: Point) -> Point:
    return a[0] - b[0], a[1] - b[1]


def _len(v: Point) -> float:
    return math.hypot(v[0], v[1])


def _unit(v: Point) -> Point:
    n = _len(v)
    if n < EPS:
        raise RouteError("two consecutive waypoints coincide")
    return v[0] / n, v[1] / n


def _sign(v: float) -> float:
    return 1.0 if v > 0 else -1.0 if v < 0 else 0.0


def legs(a: Point, b: Point, style: str, bend: str | None) -> list[Point]:
    """The intermediate bend point(s) Altium's router puts between two waypoints in a corner style (excluding a, b)."""
    dx, dy = b[0] - a[0], b[1] - a[1]
    if style in ("any", "rounded") or abs(dx) < EPS or abs(dy) < EPS:
        return []
    if style in ("90", "90-arc"):
        return [(b[0], a[1])] if (bend or "x-first") == "x-first" else [(a[0], b[1])]
    if abs(abs(dx) - abs(dy)) < EPS:
        return []
    diag = min(abs(dx), abs(dy))
    d = (_sign(dx) * diag, _sign(dy) * diag)
    if (bend or "straight-first") == "diagonal-first":
        return [(a[0] + d[0], a[1] + d[1])]
    return [(b[0] - d[0], b[1] - d[1])]


def expand_corners(points: list[Point], style: str, bend: str | None) -> list[Point]:
    out = [points[0]]
    for a, b in zip(points, points[1:]):
        out.extend(legs(a, b, style, bend))
        out.append(b)
    # Drop collinear interior points (a straight run through a waypoint is one segment).
    clean = [out[0]]
    for i in range(1, len(out) - 1):
        u, v = _sub(out[i], clean[-1]), _sub(out[i + 1], out[i])
        if _len(u) < EPS:
            continue
        if abs(u[0] * v[1] - u[1] * v[0]) < EPS * max(1.0, _len(u) * _len(v)) and u[0] * v[0] + u[1] * v[1] > 0:
            continue
        clean.append(out[i])
    if _len(_sub(out[-1], clean[-1])) > EPS:
        clean.append(out[-1])
    return clean


def offset_polyline(points: list[Point], d: float) -> list[Point]:
    """The parallel polyline at distance d (positive = left of travel), corners joined by a miter."""
    if abs(d) < EPS:
        return list(points)
    normals = []
    for a, b in zip(points, points[1:]):
        u = _unit(_sub(b, a))
        normals.append((-u[1], u[0]))
    out = [(points[0][0] + normals[0][0] * d, points[0][1] + normals[0][1] * d)]
    for i in range(1, len(points) - 1):
        n1, n2 = normals[i - 1], normals[i]
        dot = n1[0] * n2[0] + n1[1] * n2[1]
        if dot < -0.99:
            raise RouteError("a path turns back on itself (cannot offset a 180-degree turn)")
        k = d / (1 + dot)
        out.append((points[i][0] + (n1[0] + n2[0]) * k, points[i][1] + (n1[1] + n2[1]) * k))
    out.append((points[-1][0] + normals[-1][0] * d, points[-1][1] + normals[-1][1] * d))
    return out


def turn(a: Point, v: Point, b: Point) -> tuple[float, float]:
    """(turn angle in radians 0..pi, +1 left / -1 right) at vertex v."""
    u1, u2 = _unit(_sub(v, a)), _unit(_sub(b, v))
    cross = u1[0] * u2[1] - u1[1] * u2[0]
    dot = max(-1.0, min(1.0, u1[0] * u2[0] + u1[1] * u2[1]))
    return math.acos(dot), _sign(cross)


FEATURE_TOL = 1e-6  # mm: a leg piece this short is no piece at all (it is dropped, not a sub-feature track)


def _sub_feature(r: float, left_in: float, left_out: float | None, min_feature: float | None) -> str | None:
    """Why an arc corner would make a sub-feature object (COMPILE-FILLET1): "radius" when the arc radius is below
    ``min_feature``, "leg" when the track piece it leaves before (or after) it is shorter but not zero; else None."""
    if not min_feature:
        return None
    if r < min_feature - FEATURE_TOL:
        return "radius"
    if any(x is not None and FEATURE_TOL < x < min_feature - FEATURE_TOL for x in (left_in, left_out)):
        return "leg"
    return None


def segments(points: list[Point], *, arc_radius: float | None = None, miter: float | None = None,
             radius_shift: list[float] | None = None, notes: list[str] | None = None, where: str = "",
             cuts: list[tuple[Point, Point, Point]] | None = None, min_feature: float | None = None,
             plain: list[dict[str, Any]] | None = None) -> list[dict[str, Any]]:
    """Tracks (and arcs) along a polyline: an arc of radius arc_radius (minus radius_shift[i] * turn side at interior
    vertex i, which keeps the arcs of offset paths concentric) or a miter chamfer of leg length miter at each corner.

    With ``min_feature`` (mm, COMPILE-FILLET1) an arc corner whose radius, or the leg piece it leaves before it (or
    after it, at the last corner), would be shorter than ``min_feature`` but not zero is emitted as a plain corner:
    no sub-feature arc or track. Each such corner is appended to ``plain`` as ``{"at", "radius", "reason"}``."""
    pieces: list[dict[str, Any]] = []
    cursor = points[0]
    for i in range(1, len(points) - 1):
        a, v, b = points[i - 1], points[i], points[i + 1]
        phi, side = turn(a, v, b)
        if phi < 1e-6:
            continue
        u1, u2 = _unit(_sub(v, a)), _unit(_sub(b, v))
        room = min(_len(_sub(v, cursor)), _len(_sub(b, v)) / 2)
        if arc_radius:
            r = arc_radius - (radius_shift[i] if radius_shift else 0.0) * side
            t = r * math.tan(phi / 2)
            if r <= EPS or t > room + EPS:
                t = min(max(t, 0.0), room)
                r = t / math.tan(phi / 2) if t > EPS else 0.0
                if notes is not None:
                    notes.append(f"{where}: arc at ({v[0]:.3f}, {v[1]:.3f}) reduced to radius {r:.3f} mm (legs too short)")
            if r <= EPS:
                continue
            why = _sub_feature(r, _len(_sub(v, cursor)) - t,
                               _len(_sub(b, v)) - t if i == len(points) - 2 else None, min_feature)
            if why:
                if plain is not None:
                    plain.append({"at": v, "radius": r, "reason": why})
                if notes is not None:
                    notes.append(f"{where}: arc at ({v[0]:.3f}, {v[1]:.3f}) radius {r:.3f} mm is a plain corner "
                                 f"({why} below the {min_feature:.3f} mm minimum feature)")
                pieces.append({"kind": "track", "a": cursor, "b": v})
                cursor = v
                continue
            p1, p2 = (v[0] - u1[0] * t, v[1] - u1[1] * t), (v[0] + u2[0] * t, v[1] + u2[1] * t)
            n = (-u1[1] * side, u1[0] * side)
            c = (p1[0] + n[0] * r, p1[1] + n[1] * r)
            a1, a2 = math.degrees(math.atan2(p1[1] - c[1], p1[0] - c[0])), math.degrees(math.atan2(p2[1] - c[1], p2[0] - c[0]))
            pieces.append({"kind": "track", "a": cursor, "b": p1})
            start, end = (a1, a2) if side > 0 else (a2, a1)
            pieces.append({"kind": "arc", "c": c, "r": r, "start": round(start, 9) % 360.0, "end": round(end, 9) % 360.0, "p1": p1, "p2": p2})
            cursor = p2
        elif miter:
            t = min(miter, room)
            p1, p2 = (v[0] - u1[0] * t, v[1] - u1[1] * t), (v[0] + u2[0] * t, v[1] + u2[1] * t)
            pieces.append({"kind": "track", "a": cursor, "b": p1})
            pieces.append({"kind": "track", "a": p1, "b": p2})
            if cuts is not None:
                cuts.append((v, p1, p2))
            cursor = p2
        else:
            pieces.append({"kind": "track", "a": cursor, "b": v})
            cursor = v
    pieces.append({"kind": "track", "a": cursor, "b": points[-1]})
    return [p for p in pieces if p["kind"] == "arc" or _len(_sub(p["b"], p["a"])) > 1e-6]


# ----------------------------------------------------------------------------------------------- spec handling

def _only(value: Any, fields: set[str], where: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        raise RouteError(f"{where} must be an object")
    unknown = sorted(set(value) - fields)
    if unknown:
        raise RouteError(f"{where}: unknown field(s) {', '.join(unknown)} (allowed: {', '.join(sorted(fields))})")
    return value


def _batch_name(value: Any) -> str:
    if not isinstance(value, str) or not value or len(value) > 40 or not all(c.isalnum() or c in "-_." for c in value):
        raise RouteError("batch must be 1-40 characters of letters, digits, '-', '_' or '.'")
    return value


class Rules:
    """Dominant rules per net from pcb.routing.context (board mm)."""

    def __init__(self, context: dict[str, Any]):
        self.width: dict[tuple[str, str], float] = {}
        self.via: dict[str, tuple[float, float]] = {}
        self.pair: dict[str, tuple[float, float]] = {}
        rules = context.get("rules") or {}
        for net, layer, _mn, pref, _mx, _rule in (rules.get("width") or {}).get("rows") or []:
            self.width[(net.upper(), layer.upper())] = pref
        for net, _mn, pref_d, _mx, _mh, pref_h, _xh, _rule in (rules.get("via") or {}).get("rows") or []:
            self.via[net.upper()] = (pref_d, pref_h)
        for row in (rules.get("diff_pair") or {}).get("rows") or []:
            # ROUTE-DSL1C-A rows: net, layer, min/pref/max width, min/pref/max gap, rule (first layer row or "*" wins);
            # older replies: net, min_w, pref_w, min_g, pref_g, rule.
            pref = (row[3], row[6]) if len(row) >= 9 else (row[2], row[4])
            self.pair.setdefault(row[0].upper(), pref)
        self.pads = {row[0].upper(): (row[2], row[3], row[1], row[4]) for row in (context.get("pads") or {}).get("rows") or []}
        self.layers = [row[0] for row in (context.get("layers") or {}).get("rows") or [] if row[1] == "signal"]

    def width_of(self, net: str, layer: str) -> float:
        for key in ((net.upper(), layer.upper()), (net.upper(), "*")):
            if key in self.width:
                return self.width[key]
        raise RouteError(f"no width rule applies to net {net} on {layer}: give width_mm")

    def via_of(self, net: str) -> tuple[float, float]:
        if net.upper() in self.via:
            return self.via[net.upper()]
        raise RouteError(f"no routing via style rule applies to net {net}: give via diameter_mm/hole_mm")

    def pad(self, ref: str) -> tuple[float, float, str | None, str | None]:
        hit = self.pads.get(ref.upper())
        if hit is None and (copies := sorted(k for k in self.pads if k.startswith(ref.upper() + "#"))):
            raise RouteError(f"pad {ref} is not unique (one name on several pads): use one of " + ", ".join(
                f"{k} ({self.pads[k][0]}, {self.pads[k][1]})" for k in copies))
        if hit is None:
            raise RouteError(f"pad {ref} not found (pads are read for the batch's nets and escape components)")
        return hit


def nets_of(spec: dict[str, Any]) -> list[str]:
    nets: set[str] = set()
    for path in spec.get("paths") or []:
        if not isinstance(path, dict):
            continue
        if path.get("net"):
            nets.add(path["net"])
        if isinstance(path.get("pair"), dict):
            nets.update(v for k, v in path["pair"].items() if k in ("p", "n") and isinstance(v, str))
        if isinstance(path.get("bus"), dict):
            nets.update(v for v in path["bus"].get("nets") or [] if isinstance(v, str))
    return sorted(nets)


def escape_components(spec: dict[str, Any]) -> list[str]:
    out = set()
    for path in spec.get("paths") or []:
        if isinstance(path, dict) and isinstance(path.get("escape"), dict) and isinstance(path["escape"].get("pad"), str):
            out.add(path["escape"]["pad"].split(".")[0])
    return sorted(out)


def _point(value: Any, rules: Rules, where: str) -> tuple[Point, dict[str, Any] | None]:
    """A waypoint: [x, y], "U1.A1" (pad centre) or {"via": [x, y] | "U1.A1", "layer": next layer, "span": [a, b]}."""
    if isinstance(value, str):
        x, y, _net, _layer = rules.pad(value)
        return (float(x), float(y)), None
    if isinstance(value, (list, tuple)) and len(value) == 2 and all(isinstance(v, (int, float)) for v in value):
        return (float(value[0]), float(value[1])), None
    if isinstance(value, dict):
        _only(value, {"via", "layer", "span", "diameter_mm", "hole_mm"}, where)
        p, _ = _point(value.get("via"), rules, where)
        return p, value
    raise RouteError(f"{where}: a waypoint is [x, y], a pad reference or {{via: [x, y], layer}}")


def _members(path: dict[str, Any], rules: Rules, layer: str) -> list[dict[str, Any]]:
    """(net, offset, width) of each member path: one, a differential pair or a bus."""
    if path.get("pair") is not None:
        pair = _only(path["pair"], {"p", "n", "gap_mm", "width_mm"}, f"path {path.get('id')} pair")
        p, n = pair.get("p"), pair.get("n")
        if not isinstance(p, str) or not isinstance(n, str):
            raise RouteError(f"path {path.get('id')}: pair needs p and n nets")
        rule = rules.pair.get(p.upper()) or rules.pair.get(n.upper())
        width = pair.get("width_mm") or (rule[0] if rule else None) or rules.width_of(p, layer)
        gap = pair.get("gap_mm") or (rule[1] if rule else None)
        if not gap:
            raise RouteError(f"path {path.get('id')}: no differential-pair rule applies to {p}/{n}: give pair.gap_mm")
        half = (gap + width) / 2
        return [{"net": p, "offset": half, "width": width}, {"net": n, "offset": -half, "width": width}]
    if path.get("bus") is not None:
        bus = _only(path["bus"], {"nets", "pitch_mm", "width_mm"}, f"path {path.get('id')} bus")
        nets = bus.get("nets")
        if not isinstance(nets, list) or len(nets) < 2 or not all(isinstance(v, str) for v in nets):
            raise RouteError(f"path {path.get('id')}: bus needs nets (two or more, left to right of travel)")
        pitch = bus.get("pitch_mm")
        if not isinstance(pitch, (int, float)) or pitch <= 0:
            raise RouteError(f"path {path.get('id')}: bus needs pitch_mm > 0")
        count = len(nets)
        return [{"net": net, "offset": ((count - 1) / 2 - i) * pitch, "width": bus.get("width_mm") or rules.width_of(net, layer)}
                for i, net in enumerate(nets)]
    net = path.get("net")
    if not isinstance(net, str):
        raise RouteError(f"path {path.get('id')}: give net (or pair / bus)")
    return [{"net": net, "offset": 0.0, "width": path.get("width_mm") or rules.width_of(net, layer)}]


def _escape_points(path: dict[str, Any], rules: Rules) -> list[Any]:
    esc = _only(path["escape"], {"pad", "dir", "length_mm", "via"}, f"path {path.get('id')} escape")
    ref = esc.get("pad")
    x, y, _net, _layer = rules.pad(ref)
    direction = esc.get("dir")
    angle = DIRECTIONS.get(str(direction).upper()) if isinstance(direction, str) else direction
    if not isinstance(angle, (int, float)):
        raise RouteError(f"path {path.get('id')}: escape dir is one of {', '.join(DIRECTIONS)} or an angle in degrees")
    length = esc.get("length_mm")
    if length is None:
        designator = ref.split(".")[0].upper()
        others = [(px, py) for key, (px, py, _n, _l) in rules.pads.items() if key.split(".")[0] == designator and (px, py) != (x, y)]
        steps = [d for d in (abs(px - x) for px, _ in others) if d > 1e-6] + [d for d in (abs(py - y) for _, py in others) if d > 1e-6]
        if not steps:
            raise RouteError(f"path {path.get('id')}: escape needs length_mm (no neighbouring pad to take the pitch from)")
        pitch = min(steps)
        length = pitch * math.sqrt(2) / 2 if angle % 90 else pitch / 2
    end = (round(x + length * math.cos(math.radians(angle)), 6), round(y + length * math.sin(math.radians(angle)), 6))
    via = esc.get("via", True)
    return [ref, {"via": list(end)} if via else list(end)]


def expand(spec: dict[str, Any], rules: Rules) -> tuple[list[dict[str, Any]], list[str]]:
    """All member primitives of a batch in the board frame (mm), each tagged with its path id; plus notes."""
    _only(spec, SPEC_FIELDS, "paths spec")
    defaults = _only(spec.get("defaults") or {}, {"style", "bend", "arc_radius_mm", "miter_mm", "layer", "via"}, "defaults")
    paths = spec.get("paths")
    if not isinstance(paths, list) or not paths:
        raise RouteError("paths must be a non-empty list")
    seen: set[str] = set()
    out: list[dict[str, Any]] = []
    notes: list[str] = []
    cuts: list[tuple[str, str, str, Point, Point, Point]] = []   # (path, net, layer, cut corner, chamfer start, chamfer end)
    for index, raw in enumerate(paths):
        path = {**{k: v for k, v in defaults.items() if k != "via"}, **_only(raw, PATH_FIELDS, f"paths[{index}]")}
        pid = path.get("id")
        if not isinstance(pid, str) or not pid or "/" in pid:
            raise RouteError(f"paths[{index}]: id is a non-empty string without '/'")
        if pid in seen:
            raise RouteError(f"duplicate path id {pid}")
        seen.add(pid)
        style = str(path.get("style") or "any")
        if style not in STYLES:
            raise RouteError(f"path {pid}: style {style!r} is not one of {', '.join(STYLES)}")
        bend = path.get("bend")
        if bend is not None and bend not in BENDS.get(style, ()):
            raise RouteError(f"path {pid}: bend {bend!r} does not apply to style {style} ({', '.join(BENDS.get(style, ())) or 'no bend choice'})")
        layer = path.get("layer")
        if path.get("escape") is not None:
            raw_points = _escape_points(path, rules)
            layer = layer or rules.pad(path["escape"]["pad"])[3]
            if not path.get("net"):
                path["net"] = rules.pad(path["escape"]["pad"])[2]
        else:
            raw_points = path.get("points")
        if not isinstance(layer, str) or layer.lower() in ("multi-layer", "multilayer"):
            layer = rules.layers[0] if layer in (None, "Multi-Layer", "MultiLayer") and rules.layers else layer
        if not isinstance(layer, str):
            raise RouteError(f"path {pid}: give layer")
        if not isinstance(raw_points, list) or len(raw_points) < 2:
            raise RouteError(f"path {pid}: points needs at least two waypoints")
        arc = path.get("arc_radius_mm")
        if style in ARC_STYLES and not arc:
            raise RouteError(f"path {pid}: style {style} needs arc_radius_mm")
        if arc and style not in ARC_STYLES:
            raise RouteError(f"path {pid}: arc_radius_mm applies to the arc styles only ({', '.join(sorted(ARC_STYLES))})")
        miter = path.get("miter_mm")
        if miter and style in ARC_STYLES:
            raise RouteError(f"path {pid}: miter_mm applies to the non-arc styles only")
        members = _members(path, rules, layer)
        # Split the waypoints into runs per layer at via markers.
        parsed = [_point(p, rules, f"path {pid} point {i}") for i, p in enumerate(raw_points)]
        runs: list[tuple[str, list[Point]]] = []
        vias: list[tuple[int, dict[str, Any], str, str]] = []   # (run index end, marker, from layer, to layer)
        current_layer, current = layer, [parsed[0][0]]
        for i, (p, marker) in enumerate(parsed[1:], start=1):
            current.append(p)
            if marker is not None:
                if i == len(parsed) - 1 and not marker.get("layer"):
                    runs.append((current_layer, current))
                    vias.append((len(runs) - 1, marker, current_layer, current_layer))
                    current = []
                    break
                runs.append((current_layer, current))
                nxt = marker.get("layer") or current_layer
                vias.append((len(runs) - 1, marker, current_layer, nxt))
                current_layer, current = nxt, [p]
        if len(current) >= 2:
            runs.append((current_layer, current))
        start_pads, end_pads = path.get("start_pads"), path.get("end_pads")
        for k, member in enumerate(members):
            for r, (run_layer, pts) in enumerate(runs):
                centre = expand_corners(pts, style, bend)
                if len(centre) < 2:
                    continue
                line = offset_polyline(centre, member["offset"])
                if r == 0 and start_pads:
                    line = [_point(start_pads[k], rules, f"path {pid} start_pads")[0]] + line
                if r == len(runs) - 1 and end_pads:
                    line = line + [_point(end_pads[k], rules, f"path {pid} end_pads")[0]]
                shift = [member["offset"]] * len(line)
                width = member["width"] if run_layer == layer or path.get("width_mm") or path.get("pair") or path.get("bus") else rules.width_of(member["net"], run_layer)
                mine: list[tuple[Point, Point, Point]] = []
                for piece in segments(line, arc_radius=arc, miter=miter, radius_shift=shift if (path.get("pair") or path.get("bus")) else None,
                                      notes=notes, where=f"path {pid}", cuts=mine):
                    out.append({**piece, "path": pid, "net": member["net"], "layer": run_layer, "width": width})
                cuts.extend((pid, member["net"], run_layer, *c) for c in mine)
            for r, marker, from_layer, to_layer in vias:
                centre = expand_corners(runs[r][1], style, bend)
                at = offset_polyline(centre, member["offset"])[-1] if len(centre) >= 2 else centre[-1]
                # Via size: the marker, else the path's or the batch defaults' "via", else the net's routing via rule.
                given = path.get("via") or defaults.get("via") or {}
                if not isinstance(given, dict) or any(k in given and not isinstance(given[k], (int, float)) for k in ("diameter_mm", "hole_mm")):
                    raise RouteError(f"path {pid}: via is {{diameter_mm, hole_mm}} in mm (numbers)")
                if bool(given.get("diameter_mm")) != bool(given.get("hole_mm")):
                    note = f"path {pid}: via gives only one of diameter_mm/hole_mm: the net's routing via rule is used for both"
                    if note not in notes:
                        notes.append(note)
                d, h = (given["diameter_mm"], given["hole_mm"]) if given.get("diameter_mm") and given.get("hole_mm") else rules.via_of(member["net"])
                span = marker.get("span") or [None, None]
                out.append({"kind": "via", "path": pid, "net": member["net"], "at": at, "diameter": marker.get("diameter_mm") or d,
                            "hole": marker.get("hole_mm") or h, "start_layer": span[0], "stop_layer": span[1], "from": from_layer, "to": to_layer})
    snap_joins(out, cuts, notes)
    return out, notes


def _on_segment(p: Point, a: Point, b: Point, eps: float = 1e-6) -> bool:
    ab, ap = _sub(b, a), _sub(p, a)
    length = _len(ab)
    if length < eps:
        return _len(ap) < eps
    return abs(ab[0] * ap[1] - ab[1] * ap[0]) / length < eps and -eps <= (ab[0] * ap[0] + ab[1] * ap[1]) / length <= length + eps


def snap_joins(pieces: list[dict[str, Any]], cuts: list[tuple[str, str, str, Point, Point, Point]], notes: list[str]) -> None:
    """A path that ends (or starts) on a corner point of another path of its net that a miter chamfer removed would end off the
    copper. Its end moves onto the chamfer: where its own last leg meets the chamfer (direction kept), else the nearest point."""
    for pid, net, layer, corner, c1, c2 in cuts:
        for piece in pieces:
            if piece["kind"] != "track" or piece["net"] != net or piece["layer"] != layer or piece["path"] == pid:
                continue
            for end, other in (("a", "b"), ("b", "a")):
                if _len(_sub(piece[end], corner)) > 1e-6:
                    continue
                if any(q is not piece and q["kind"] == "track" and q["net"] == net and q["layer"] == layer
                       and (_on_segment(corner, q["a"], q["b"])) for q in pieces):
                    continue   # the corner is still on other copper of the net
                start, d = piece[other], _sub(corner, piece[other])
                e = _sub(c2, c1)
                den = d[0] * e[1] - d[1] * e[0]
                at = None
                if abs(den) > 1e-12:
                    t = ((c1[0] - start[0]) * e[1] - (c1[1] - start[1]) * e[0]) / den
                    u = ((c1[0] - start[0]) * d[1] - (c1[1] - start[1]) * d[0]) / den
                    if t > 1e-9 and -1e-9 <= u <= 1 + 1e-9:
                        at = (start[0] + d[0] * t, start[1] + d[1] * t)
                if at is None:
                    ee = e[0] * e[0] + e[1] * e[1]
                    k = 0.0 if ee < 1e-18 else max(0.0, min(1.0, ((corner[0] - c1[0]) * e[0] + (corner[1] - c1[1]) * e[1]) / ee))
                    at = (c1[0] + e[0] * k, c1[1] + e[1] * k)
                piece[end] = at
                notes.append(f"path {piece['path']}: join at ({corner[0]:.3f}, {corner[1]:.3f}) moved to ({at[0]:.4f}, {at[1]:.4f}) "
                             f"on the miter chamfer of path {pid} (the corner point itself is not copper)")


# ----------------------------------------------------------------------------------------------- routes and ownership

def ownership_namespace(prefix: str) -> int:
    digest = hashlib.sha256(("pcb-topology:" + prefix).encode()).digest()
    return 0x20000000 | ((int.from_bytes(digest[:2], "little") & 0x1FFF) << 16)


def assign_ownership(prefix: str, ids: list[str]) -> dict[str, int]:
    """The ownership index pcb.routing.topology.apply gives each id (PcbTopologyActions.AssignOwnership): the hashed
    16-bit item, or the next free item when an earlier id (ordinal order) took it."""
    if len(set(ids)) != len(ids):
        raise RouteError("duplicate route id")
    space, used, out = ownership_namespace(prefix), set(), {}
    for rid in sorted(ids):
        item = int.from_bytes(hashlib.sha256(("pcb-topology-item:" + prefix + "\n" + rid).encode()).digest()[:2], "little") or 1
        while item in used:
            item = 1 if item == 0xFFFF else item + 1
        used.add(item)
        out[rid] = space | item
    return out


def _nm(v: float) -> int:
    return int(round(v * NM))


def routes(pieces: list[dict[str, Any]], origin: list[int], default_span: tuple[str, str]) -> list[dict[str, Any]]:
    """pcb.routing.topology.apply routes (absolute nm); ids are path/net/kind/index."""
    out, counter = [], {}
    ox, oy = origin
    for piece in pieces:
        key = (piece["path"], piece["net"], piece["kind"])
        counter[key] = counter.get(key, 0) + 1
        rid = f"{piece['path']}/{piece['net']}/{piece['kind']}{counter[key]}"
        if piece["kind"] == "track":
            props = {"net_name": piece["net"], "layer": piece["layer"], "start_nm": [_nm(piece["a"][0]) + ox, _nm(piece["a"][1]) + oy],
                     "end_nm": [_nm(piece["b"][0]) + ox, _nm(piece["b"][1]) + oy], "width_nm": _nm(piece["width"])}
        elif piece["kind"] == "arc":
            props = {"net_name": piece["net"], "layer": piece["layer"], "center_nm": [_nm(piece["c"][0]) + ox, _nm(piece["c"][1]) + oy],
                     "radius_nm": _nm(piece["r"]), "line_width_nm": _nm(piece["width"]),
                     "start_angle_udeg": int(round(piece["start"] * 1e6)),
                     # Altium stores an end angle of 0 as 360 (save/reopen readback): emit it that way.
                     "end_angle_udeg": int(round(piece["end"] * 1e6)) or 360_000_000}
        else:
            props = {"net_name": piece["net"], "at_nm": [_nm(piece["at"][0]) + ox, _nm(piece["at"][1]) + oy], "diameter_nm": _nm(piece["diameter"]),
                     "hole_diameter_nm": _nm(piece["hole"]), "start_layer": piece.get("start_layer") or default_span[0],
                     "stop_layer": piece.get("stop_layer") or default_span[1], "locked": False}
        out.append({"id": rid, "family": piece["kind"], "properties": props})
    return out


def plan_hash(value: dict[str, Any]) -> str:
    body = {k: v for k, v in value.items() if k != "plan_sha256"}
    return hashlib.sha256(json.dumps(body, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


def build_plan(spec: dict[str, Any], context: dict[str, Any], check: Callable[[list[dict[str, Any]], str], dict[str, Any]],
               *, owned_before: int = 0) -> dict[str, Any]:
    """Expand a batch against the board's rules (context) and check it (read-only). No host write."""
    batch = _batch_name(spec.get("batch"))
    prefix = "route-" + batch
    rules = Rules(context)
    pieces, notes = expand(spec, rules)
    if not rules.layers:
        raise RouteError("the context lists no signal layer")
    span = (rules.layers[0], rules.layers[-1])
    route_list = routes(pieces, context.get("board_origin_nm") or [0, 0], span)
    owners = assign_ownership(prefix, [r["id"] for r in route_list])
    checked = check([{"id": r["id"], "group": r["id"].split("/")[0], "family": r["family"], "properties": r["properties"]} for r in route_list], prefix)
    violations = checked.get("violations") or []
    value = {
        "schema": PLAN_SCHEMA, "version": PLAN_VERSION,
        "batch": batch, "managed_prefix": prefix,
        "source": {"path": context.get("path"), "sha256": context.get("sha256")},
        "spec_sha256": hashlib.sha256(json.dumps(spec, sort_keys=True, separators=(",", ":")).encode()).hexdigest(),
        "counts": {"paths": len(spec["paths"]), "tracks": sum(1 for p in pieces if p["kind"] == "track"),
                   "arcs": sum(1 for p in pieces if p["kind"] == "arc"), "vias": sum(1 for p in pieces if p["kind"] == "via"),
                   "owned_before": owned_before, "checked_pairs": checked.get("checked_pairs")},
        "notes": notes,
        "include_pours": bool(checked.get("include_pours", False)),
        "pours_crossed": checked.get("pours_crossed") or [],
        "violation_count": checked.get("violation_count", len(violations)),
        "violations": violations,
        "routes": route_list,
        "ownership": owners,
    }
    value["plan_sha256"] = plan_hash(value)
    return value


# ----------------------------------------------------------------------------------------------- host plumbing

def _result(value: Any) -> Any:
    return value.get("result", value) if isinstance(value, dict) else value


def host_context(bridge: Any, path: str, **selection: Any) -> dict[str, Any]:
    params = {"path": path, **{k: v for k, v in selection.items() if v is not None}}
    return _result(bridge.call("pcb.routing.context", params))


def host_plan(bridge: Any, path: str, spec: dict[str, Any]) -> dict[str, Any]:
    nets = nets_of(spec)
    if not nets:
        raise RouteError("the batch names no net")
    context = host_context(bridge, path, nets=nets, include=["rules", "pads", "layers"], max_rows=100000)
    escapes = escape_components(spec)
    if escapes:   # all escape components' pads in one read (no rules: their other nets are not part of the batch)
        extra = host_context(bridge, path, components=escapes, include=["pads"], max_rows=100000)
        context.setdefault("pads", {"columns": extra["pads"]["columns"], "rows": []})["rows"].extend(extra["pads"]["rows"])
        if extra.get("sha256") != context.get("sha256"):
            raise RouteError("the PcbDoc changed while it was read: plan again")
    prefix = "route-" + _batch_name(spec.get("batch"))
    owned = _result(bridge.call("pcb.routing.topology.inspect", {"path": path, "managed_prefix": prefix}))

    def check(primitives: list[dict[str, Any]], ignore: str) -> dict[str, Any]:
        result = _result(bridge.call("pcb.routing.paths.check", {"path": path, "primitives": primitives, "ignore_prefix": ignore}))
        if result.get("sha256") != context.get("sha256"):
            raise RouteError("the PcbDoc changed while it was read: plan again")
        return result
    return build_plan(spec, context, check, owned_before=len(owned.get("routes") or []))


def violation_key(row: dict[str, Any]) -> str:
    """DRC row identity for a delta: rule + descriptor (Altium renumbers violation names on every run). An unrouted
    connection is renamed when one end gets copper, so unrouted rows count per net."""
    rule = ((row.get("rule") or {}).get("name") if isinstance(row.get("rule"), dict) else row.get("rule")) or ""
    text = row.get("short_descriptor") or row.get("description") or ""
    head = "Un-Routed Net Constraint: Net "
    if text.startswith(head):
        return f"{rule}|unrouted|{text[len(head):].split(' Between ')[0]}"
    return f"{rule}|{text}"


def drc_delta(before: dict[str, Any], after: dict[str, Any], *, limit: int = 50) -> dict[str, Any]:
    """Rows added/removed between two pcb.drc results (multiset by violation_key) and unrouted connections per net."""
    from collections import Counter
    rows_b, rows_a = before.get("violations") or [], after.get("violations") or []
    kb, ka = Counter(map(violation_key, rows_b)), Counter(map(violation_key, rows_a))

    def surplus(rows: list[dict[str, Any]], mine: Counter, other: Counter) -> list[dict[str, Any]]:
        seen: Counter = Counter()
        out = []
        for row in rows:
            key = violation_key(row)
            seen[key] += 1
            if seen[key] > other.get(key, 0):
                rule = row.get("rule")
                out.append({"rule": rule.get("name") if isinstance(rule, dict) else rule,
                            "descriptor": row.get("short_descriptor") or row.get("description")})
        return out
    added, removed = surplus(rows_a, ka, kb), surplus(rows_b, kb, ka)
    unrouted: dict[str, list[int]] = {}
    for key in set(kb) | set(ka):
        if "|unrouted|" in key:
            net = key.split("|unrouted|", 1)[1]
            unrouted[net] = [kb.get(key, 0), ka.get(key, 0)]
    by_rule = Counter(str(row["rule"] or "") for row in added)
    return {"before": len(rows_b), "after": len(rows_a), "added_count": len(added), "removed_count": len(removed),
            "added_by_rule": dict(sorted(by_rule.items())),
            "added": added[:limit], "removed": removed[:limit],
            "unrouted_by_net": {n: v for n, v in sorted(unrouted.items()) if v[0] != v[1]},
            "unrouted_total": [sum(v[0] for v in unrouted.values()), sum(v[1] for v in unrouted.values())]}


def plan_nets(plan_value: dict[str, Any]) -> list[str]:
    return sorted({r["properties"]["net_name"] for r in plan_value.get("routes") or [] if (r.get("properties") or {}).get("net_name")})


def host_apply(bridge: Any, plan_value: dict[str, Any], *, allow_violations: bool = False, replace: bool = False,
               drc: bool = True, repour: bool | str = True, quality: bool = True, allow_stale_pour_rows: bool = False) -> dict[str, Any]:
    """Write a plan through pcb.routing.topology.apply. The repour and the DRC gate run inside that one native write:
    repour True/"touched" (default) repours only the pours the written copper overlaps, "all" the whole board, False
    none; with drc the write is rolled back and refused (ROUTING_DRC_REGRESSION) when the DRC after it has more new
    rows than the plan declared (its violation_count, only with allow_violations). With drc and a repour the pours the
    write will touch are repoured first as the DRC baseline; rows that adds (stale pours) refuse the write
    (STALE_POUR_DRC_ROWS, rolled back) unless allow_stale_pour_rows."""
    mode = {True: "touched", False: "none"}.get(repour, repour) if isinstance(repour, bool) else str(repour)
    if mode not in ("touched", "all", "none"):
        raise RouteError(f"repour must be touched, all or none, not {repour!r}")
    repour = mode != "none"
    if plan_value.get("schema") != PLAN_SCHEMA or plan_hash(plan_value) != plan_value.get("plan_sha256"):
        raise RouteError("not an unmodified routing-paths plan (plan_sha256 does not match its content)")
    if plan_value.get("violation_count") and not allow_violations:
        raise RouteError(f"the plan has {plan_value['violation_count']} violation(s): fix the paths and plan again (or --allow-violations)")
    if plan_value["counts"].get("owned_before") and not replace:
        raise RouteError(f"batch {plan_value['batch']} already owns {plan_value['counts']['owned_before']} route(s) on the board: "
                         "apply with --replace to replace them with this plan")
    if not plan_value.get("include_pours") and not repour and not drc:
        raise RouteError("the plan was checked without poured copper: apply with a repour (default) or a DRC (drop --no-drc), "
                         "otherwise an overlap with a pour is saved unseen")
    from . import etch_daily
    path, sha = plan_value["source"]["path"], plan_value["source"]["sha256"]
    current = (etch_daily.Stager(bridge, etch_daily.load_settings()).remote_sha256(path) or "").lower().removeprefix("sha256:")
    if current != str(sha).lower().removeprefix("sha256:"):
        raise RouteError(f"the PcbDoc changed since the plan (plan {str(sha)[:12]}, now {current[:12]}): plan again")
    allowed = int(plan_value.get("violation_count") or 0) if allow_violations else 0
    applied = _result(bridge.call("pcb.routing.topology.apply", {"path": path, "expected_sha256": current, "managed_prefix": plan_value["managed_prefix"],
                                                                 "routes": plan_value["routes"], "reconnect": [], "repour": mode,
                                                                 "drc": bool(drc), "drc_allowed_new": allowed,
                                                                 **({"allow_stale_pour_rows": True} if allow_stale_pour_rows else {})}))
    out = {"status": "applied", "path": path, "batch": plan_value["batch"], "plan_sha256": plan_value["plan_sha256"],
           "counts": plan_value["counts"], "backup": applied.get("backup"), "output_sha256": applied.get("output_sha256"),
           "changes": {op: sum(1 for c in applied.get("changes") or [] if c.get("op") == op) for op in ("create", "replace", "delete", "noop", "migrate")}}
    if applied.get("repour") is not None:
        out["repour"] = applied["repour"]
        out["repoured"] = bool(applied["repour"].get("repoured_count"))
    if applied.get("drc") is not None:
        out["drc"] = applied["drc"]
    crossed = plan_value.get("pours_crossed") or []
    out["pours_crossed"] = crossed
    out["warnings"] = [f"polygon {c.get('name')} ({c.get('net')}, {c.get('layer')}) is "
                       + ", ".join(k for k in ("shelved", "locked") if c.get(k)) + ("" if c.get("poured") else (", " if c.get("shelved") or c.get("locked") else "") + "not poured")
                       + ": a repour does not clear it from the new copper" for c in crossed if not c.get("repours", True)]
    if crossed and not repour:
        out["warnings"].append(f"{len(crossed)} polygon(s) crossed and no repour: their copper overlaps the new copper until repoured")
    # The routes are saved at this point: a later failure is reported in the result with the backup and hash, never raised.
    errors: list[dict[str, str]] = []

    def step(name: str, fn: Callable[[], Any]) -> Any:
        try:
            return fn()
        except Exception as exc:  # noqa: BLE001 - reported, the write above stands
            errors.append({"step": name, "error": f"{type(exc).__name__}: {exc}"})
            return None
    nets = plan_nets(plan_value)
    if quality and nets:
        q = step("quality", lambda: host_quality(bridge, path, nets=nets, include_rules=True))
        if q is not None:
            out["quality"] = {k: v for k, v in q.items() if k in ("nets", "pairs")}
    if errors:
        out["post_write_errors"] = errors
    return out


def host_quality(bridge: Any, path: str, **selection: Any) -> dict[str, Any]:
    params = {"path": path, **{k: v for k, v in selection.items() if v is not None}}
    return _result(bridge.call("pcb.routing.quality", params))


def host_corridors(bridge: Any, path: str, **params: Any) -> dict[str, Any]:
    return _result(bridge.call("pcb.routing.corridors", {"path": path, **{k: v for k, v in params.items() if v is not None}}))


def host_vias(bridge: Any, path: str, **params: Any) -> dict[str, Any]:
    return _result(bridge.call("pcb.routing.vias.suggest", {"path": path, **{k: v for k, v in params.items() if v is not None}}))


def corridor_lines(value: dict[str, Any]) -> list[str]:
    """One line per band: offsets (left of travel positive), parallel fits, suggested centreline, bounding copper, re-check."""
    lines = [f"{value.get('path')} sha256 {str(value.get('sha256'))[:12]} (board frame, mm); corridor {value.get('from_mm')} -> {value.get('to_mm')}"
             f" net {value.get('net') or '-'}, search +/-{value.get('search_mm')}" + ("" if value.get("include_pours") else ", pours skipped")]
    for layer in value.get("layers") or []:
        table = layer["bands"]
        lines.append(f"{layer['layer']}: width {layer['width']} pitch {layer['pitch']}, {len(table['rows'])} band(s)"
                     + (f" of {table['total']} (raise --max-bands)" if table.get("total", 0) > len(table["rows"]) else "")
                     + ("" if table["rows"] else ": no free band (widen --search or try another layer)")
                     + (f"; widest blockers: {'; '.join(layer['blocked_by'])}" if layer.get("blocked_by") else ""))
        for lo, hi, fits, x1, y1, x2, y2, right, left, verified in table["rows"]:
            lines.append(f"  offset {lo:+.4f}..{hi:+.4f} fits {fits}  line ({x1}, {y1})-({x2}, {y2})  right: {right}  left: {left}  {verified}")
    lines.append("rules: " + ", ".join(f"{r['rule']} {r['gap']}" for r in value.get("rules") or []))
    lines.append("not checked: " + "; ".join(value.get("not_checked") or []) + " (--json for definitions)")
    return lines


def via_lines(value: dict[str, Any]) -> list[str]:
    mask = value.get("mask") or {}
    lines = [f"{value.get('path')} sha256 {str(value.get('sha256'))[:12]} (board frame, mm); via d/hole per net: "
             + ", ".join(f"{k} {v}" for k, v in (value.get("via") or {}).items())
             + f"; mask: {'tented' if mask.get('tented') else 'open, expansion ' + str(mask.get('via_expansion'))} ({mask.get('tented_source')}), sliver {mask.get('sliver')}"]
    lines += _table_lines("sites", value.get("sites"))
    if value.get("blocked"):
        lines.append("no legal site within reach (most frequent refusals): " + "; ".join(value["blocked"]) + " (raise --max-escape or give --angles)")
    lines += [f"warning: {w}" for w in value.get("warnings") or []]
    lines.append("rules: " + ", ".join(f"{r['rule']} {r['gap']}" for r in value.get("rules") or []))
    lines.append("not checked: " + "; ".join(value.get("not_checked") or []) + " (--json for definitions)")
    return lines


def _table_lines(name: str, table: dict[str, Any] | None) -> list[str]:
    if not table or not table.get("rows"):
        return []
    lines = [f"{name} ({table.get('total', len(table['rows']))}): " + "\t".join(table["columns"])]
    lines += ["  " + "\t".join("" if v is None else str(v) for v in row) for row in table["rows"]]
    if table.get("total"):
        lines.append(f"  ... {table['total'] - len(table['rows'])} more (raise --max-rows)")
    return lines


def context_lines(value: dict[str, Any]) -> list[str]:
    lines = [f"{value.get('path')} sha256 {str(value.get('sha256'))[:12]} (board frame, mm); nets: {', '.join(value.get('nets') or [])}"]
    lines += _table_lines("layers", value.get("layers"))
    for kind in ("width", "clearance", "via", "diff_pair"):
        lines += _table_lines(f"rule {kind}", (value.get("rules") or {}).get(kind))
    lines += _table_lines("connections", value.get("connections"))
    lines += _table_lines("pads", value.get("pads"))
    lines += _table_lines("obstacles", value.get("obstacles"))
    return lines


def quality_lines(value: dict[str, Any]) -> list[str]:
    lines = [f"{value.get('path')} sha256 {str(value.get('sha256'))[:12]} (board frame, mm)" + (f" area {value['area_mm']}" if value.get("area_mm") else "")]
    lines += _table_lines("nets", value.get("nets"))
    lines += _table_lines("classes", value.get("classes"))
    lines += _table_lines("pairs", value.get("pairs"))
    for kind in ("width", "clearance", "via", "diff_pair"):
        lines += _table_lines(f"rule {kind}", (value.get("rules") or {}).get(kind))
    if value.get("not_computed"):
        lines.append("not computed: " + ", ".join(value["not_computed"]))
    return lines


def apply_lines(value: dict[str, Any]) -> list[str]:
    r = value.get("repour") or {}
    lines = [f"{value['batch']}: applied {value['changes']} -> {str(value.get('output_sha256'))[:12]}"
             + (f" (repour {r.get('mode')}: {r.get('repoured_count', 0)} repoured" + (f", {len(r['skipped'])} skipped" if r.get("skipped") else "") + ")" if r
                else " (repoured)" if value.get("repoured") else "")
             + (f", backup {value.get('backup')}" if value.get("post_write_errors") else "")]
    lines += [f"warning: {w}" for w in value.get("warnings") or []]
    lines += [f"error after the write ({e['step']}): {e['error']}" for e in value.get("post_write_errors") or []]
    d = value.get("drc")
    if d:
        lines.append(f"drc {d['before']} -> {d['after']} rows: +{d['added_count']} -{d['removed_count']}; unrouted {d['unrouted_total'][0]} -> {d['unrouted_total'][1]}")
        from collections import Counter
        grouped = Counter((row["rule"], row["descriptor"]) for row in d["added"])
        lines += [f"  + {rule}: {text}" + (f" (x{n})" if n > 1 else "") for (rule, text), n in grouped.items()]
        if d["added_count"] > len(d["added"]):
            lines.append(f"  + ... {d['added_count'] - len(d['added'])} more; added by rule: {d.get('added_by_rule')}")
        lines += [f"  unrouted {net}: {a} -> {b}" for net, (a, b) in (d.get("unrouted_by_net") or {}).items()]
    q = value.get("quality")
    if q:
        lines += _table_lines("quality", q.get("nets"))
        lines += _table_lines("pairs", q.get("pairs"))
    return lines


def plan_lines(value: dict[str, Any]) -> list[str]:
    c = value["counts"]
    lines = [f"{value['managed_prefix']}: {c['paths']} paths -> {c['tracks']} tracks, {c['arcs']} arcs, {c['vias']} vias; "
             f"owned now {c['owned_before']}; checked pairs {c.get('checked_pairs')}; violations {value['violation_count']}"]
    lines += ["note: " + n for n in value.get("notes") or []]
    lines += [f"crosses polygon {c.get('name')} ({c.get('net')}, {c.get('layer')})" + ("" if c.get("repours", True) else ": does NOT repour (shelved/locked/not poured)")
              for c in value.get("pours_crossed") or []]
    for v in value.get("violations") or []:
        lines.append(f"violation {v.get('path')} {v.get('id')} vs {v.get('against')} at {v.get('at_mm')} rule {v.get('rule')} "
                     f"gap {v.get('gap_mm')} actual {v.get('actual_mm')}")
    lines.append(f"plan {value['plan_sha256'][:16]} (apply with: etch pcb route apply --plan FILE)")
    return lines


def _mm(nm: int | None) -> float | None:
    """Integer nm (the CLI parses every length with its unit, H170) -> mm for the host params named *_mm."""
    return None if nm is None else nm / 1_000_000


def _mm_list(values: list[int] | None) -> list[float] | None:
    return None if values is None else [nm / 1_000_000 for nm in values]


def _angles(text: str) -> list[float]:
    """--angles: comma list of finite degrees (1..36 entries; the host checks the range again)."""
    try:
        values = [float(v) for v in text.split(",")]
    except ValueError:
        values = []
    if not values or len(values) > 36 or not all(math.isfinite(v) for v in values):
        raise RouteError("--angles is a comma list of 1..36 directions in degrees, e.g. 225,270,315")
    return values


def run(args: argparse.Namespace, bridge_factory: Callable[[], Any]) -> int:
    """etch pcb route context|quality|corridors|vias|plan|apply."""
    if args.route_mode == "context":
        if not args.pcb:
            raise RouteError("etch pcb route context needs the PcbDoc host path")
        area = _mm_list(args.area_nm)
        components = [c for c in (args.component or "").split(",") if c]
        value = host_context(bridge_factory(), args.pcb, nets=args.nets.split(",") if args.nets else None, net_class=args.net_class,
                             component=components[0] if len(components) == 1 else None, components=components if len(components) > 1 else None, area_mm=area, include=args.include.split(",") if args.include else None, max_rows=args.max_rows)
        lines = context_lines(value)
    elif args.route_mode == "quality":
        if not args.pcb:
            raise RouteError("etch pcb route quality needs the PcbDoc host path")
        area = _mm_list(args.area_nm)
        pairs = [p.split("/") for p in args.pairs.split(",")] if getattr(args, "pairs", None) else None
        if pairs and any(len(p) != 2 for p in pairs):
            raise RouteError("--pairs is POS/NEG[,POS/NEG...]")
        value = host_quality(bridge_factory(), args.pcb, nets=args.nets.split(",") if args.nets else None, net_class=args.net_class,
                             area_mm=area, pairs=pairs, max_rows=args.max_rows)
        lines = quality_lines(value)
    elif args.route_mode == "corridors":
        if not args.pcb or not args.start_nm or not args.end_nm:
            raise RouteError("etch pcb route corridors needs the PcbDoc host path, --from X,Y and --to X,Y")
        value = host_corridors(bridge_factory(), args.pcb, from_mm=_mm_list(args.start_nm), to_mm=_mm_list(args.end_nm), net=args.net,
                               layers=args.layers.split(",") if args.layers else None, width_mm=_mm(args.width_nm), search_mm=_mm(args.search_nm),
                               max_bands=args.max_bands, include_pours=True if args.include_pours else None)
        lines = corridor_lines(value)
    elif args.route_mode == "vias":
        if not args.pcb or not args.pads:
            raise RouteError("etch pcb route vias needs the PcbDoc host path and --pads U1.1[,U1.2...]")
        via = None
        if args.via_nm:
            diameter, hole = _mm_list(args.via_nm)
            via = {"diameter_mm": diameter, "hole_mm": hole}
        value = host_vias(bridge_factory(), args.pcb, pads=args.pads.split(","), count=args.count, max_escape_mm=_mm(args.max_escape_nm),
                          step_mm=_mm(args.step_nm), via=via, width_mm=_mm(args.width_nm), layer=args.layer,
                          directions=_angles(args.angles) if args.angles else None,
                          tented={"yes": True, "no": False}.get(args.tented or ""), include_pours=True if args.include_pours else None)
        lines = via_lines(value)
    elif args.route_mode == "plan":
        if not args.pcb or not args.paths:
            raise RouteError("etch pcb route plan needs the PcbDoc host path and --paths")
        value = host_plan(bridge_factory(), args.pcb, json.loads(Path(args.paths).expanduser().read_text(encoding="utf-8")))
        lines = plan_lines(value)
    else:
        if not args.plan:
            raise RouteError("etch pcb route apply needs --plan (the file etch pcb route plan wrote)")
        value = host_apply(bridge_factory(), json.loads(Path(args.plan).expanduser().read_text(encoding="utf-8")),
                           allow_violations=args.allow_violations, replace=args.replace, drc=not getattr(args, "no_drc", False),
                           repour="none" if getattr(args, "no_repour", False) else "all" if getattr(args, "repour_all", False) else "touched",
                           quality=not getattr(args, "no_quality", False), allow_stale_pour_rows=getattr(args, "allow_stale_pour_rows", False))
        lines = apply_lines(value)
    if getattr(args, "out", None):
        Path(args.out).expanduser().write_text(json.dumps(value, indent=1) + "\n", encoding="utf-8")
    print(json.dumps(value, indent=1) if args.json else "\n".join(lines))
    return 0
