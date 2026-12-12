"""Offline copper checker: `etch copper check` and the etch_copper_check MCP tool (same function, same reply).

Inputs: one or more copper bundles as written (a members pull-copper reply, ``{resources: [...]}`` of a copper IR,
or a resource list; a later file wins per net) plus optional context files: a routing context
(org.etch.pcb-routing-context: pads, obstacles, layers, clearance rules) and/or a via-sites reply (its ``mask``
block: expansion, sliver, tenting). Geometry is integer nm; arcs become chords with at most 100 nm sagitta.

Classes are named after the native DRC rule kinds so rows compare with a DRC export: Clearance, ViasUnderSMD,
HoleToHoleClearance, MinimumSolderMaskSliver, UnRoutedNet, DiffPairsRouting, Width, NetAntennae; DanglingVia is
etch-only and always advisory (a via on fewer than two layers: no native twin). NetAntennae (ANTVIA1) flags a via
when no own-net track/arc ENDS inside it (rule tolerance) and no own-net pour/plane is under it (pour vs plane
unresolved); a pad or another via does not end it (CALIB12); track antennae stay native only. Width also judges a via's contact
chord with an own-net track it only touches from the side (VIANECK1, rule CHECKCONNECTEDCOPPER).
Pad-to-pad clearance (OFFCHK3): pads of two components are judged by default; pads of one component follow the
picked Clearance rule's IGNOREPADTOPADCLEARANCEINFOOTPRINT (no rules file: skipped); pad_pairs judges every pad pair
(pad/pad mask slivers are always checked, as natively). Plane reach (OFFCHK3): with plane layers in the context
stack, a drilled object of a plane net joins the plane only if its layer span covers a plane layer. Nets with context pads but no copper are UnRoutedNet per context connection. A context
``rule_enabled`` map (class -> bool) drops the rows of disabled classes. Hole-to-hole covers via holes and the
holes of through-hole pads whose context row carries ``hole_mm`` (round or slot, PADHOLE-H2H); a through-hole pad
without it (an older context, an obstacle-only pad) is not judged and a note says how many. Required clearance for a net pair is the larger of the two nets' gaps (the
dominant native rule can only be smaller or equal, so the check never misses a native row on that account)."""
from __future__ import annotations

import hashlib
import json
import heapq
import math
import re
from pathlib import Path
from typing import Any, Iterable

from . import copper_ir, drc_rules
from .etch_lengths import parse_length

SCHEMA = "org.etch.pcb-copper-check"
VERSION = 1
NM = 1_000_000  # nm per mm
CLASSES = ("Clearance", "ViasUnderSMD", "HoleToHoleClearance", "MinimumSolderMaskSliver", "UnRoutedNet",
           "DiffPairsRouting", "DanglingVia", "ShortCircuit", "Width", "NetAntennae", "BoardOutlineClearance", "StalePour", "HoleSize")
RULE_ONLY = ("Width", "NetAntennae", "BoardOutlineClearance", "HoleSize")  # judged only with a rules file (no default limit)
WIDTH_TOL_NM = 3  # Altium stores lengths in 1/10000 mil (2.54 nm)
DEFAULTS_NM = {"clearance": 254_000, "hole_gap": 254_000, "mask_sliver": 254_000, "mask_expansion": 101_600, "plane_clearance": 200_000}
TOUCH_NM = 10  # copper closer than one IR grid step is connected
IU_NM = 2.54  # MIXGAPS1: Altium's internal unit (1/10000 mil); shorts and clearance compare whole units
SAGITTA_NM = 100
TOP_MAX = 50
LENGTH_OPTIONS = ("clearance", "hole_gap", "mask_sliver", "mask_expansion", "via_mask_expansion", "pair_gap",
                  "pair_max_uncoupled")


class CopperCheckError(copper_ir.CopperInputError):
    pass


# ---------------------------------------------------------------- geometry (nm, floats only inside a distance)
def _pt_seg(p, a, b):
    ax, ay = a; bx, by = b; dx, dy = bx - ax, by - ay
    n = dx * dx + dy * dy
    t = 0.0 if n == 0 else max(0.0, min(1.0, ((p[0] - ax) * dx + (p[1] - ay) * dy) / n))
    q = (ax + t * dx, ay + t * dy)
    return math.hypot(p[0] - q[0], p[1] - q[1]), q


def _cross(o, a, b):
    return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])


def _seg_seg(a, b, c, d):
    """(distance, point between the closest points) of two segments."""
    d1, d2, d3, d4 = _cross(c, d, a), _cross(c, d, b), _cross(a, b, c), _cross(a, b, d)
    if ((d1 > 0) != (d2 > 0)) and ((d3 > 0) != (d4 > 0)) and d1 and d2 and d3 and d4:
        t = d1 / (d1 - d2)
        return 0.0, (a[0] + t * (b[0] - a[0]), a[1] + t * (b[1] - a[1]))
    best = None
    for p, (s, e) in ((a, (c, d)), (b, (c, d)), (c, (a, b)), (d, (a, b))):
        dist, q = _pt_seg(p, s, e)
        if best is None or dist < best[0]:
            best = (dist, ((p[0] + q[0]) / 2, (p[1] + q[1]) / 2))
    return best


def _rect_edges(r):
    l, b, rr, t = r; c = [(l, b), (rr, b), (rr, t), (l, t)]
    return [(c[i], c[(i + 1) % 4]) for i in range(4)]


def _inside(p, r):
    return r[0] <= p[0] <= r[2] and r[1] <= p[1] <= r[3]


def _core_edges(core):
    """PADGEOM1: outline segments of a core: ('seg', a, b) itself, a 'rect' box (l, b, r, t), a 'poly' ring (a pad at a
    non-orthogonal rotation: its own rectangle turned by the pad rotation)."""
    if core[0] == "seg":
        return [(core[1], core[2])]
    if core[0] == "rect":
        return _rect_edges(core[1])
    pts = core[1]
    return [(pts[i], pts[(i + 1) % len(pts)]) for i in range(len(pts))]


def _core_box(core):
    if core[0] == "rect":
        return core[1]
    pts = (core[1], core[2]) if core[0] == "seg" else core[1]
    xs = [q[0] for q in pts]; ys = [q[1] for q in pts]
    return (min(xs), min(ys), max(xs), max(ys))


def _core_centre(c):
    if c[0] == "seg":
        return ((c[1][0] + c[2][0]) / 2, (c[1][1] + c[2][1]) / 2)
    if c[0] == "rect":
        return ((c[1][0] + c[1][2]) / 2, (c[1][1] + c[1][3]) / 2)
    return (sum(q[0] for q in c[1]) / len(c[1]), sum(q[1] for q in c[1]) / len(c[1]))


def _core_has(core, p):
    """PADGEOM1: p inside the area of a rect or poly core (a seg core has no area)."""
    if core[0] == "rect":
        return _inside(p, core[1])
    return core[0] == "poly" and _in_ring(p, list(core[1]))


def _core_verts(core):
    return [s for s, _e in _core_edges(core)] + ([core[2]] if core[0] == "seg" else [])


def _core_dist(x, y):
    """Distance between two cores: ('seg', a, b) or ('rect', (l, b, r, t))."""
    if x[0] == "seg" and y[0] == "seg":
        return _seg_seg(x[1], x[2], y[1], y[2])
    if x[0] == "poly" or y[0] == "poly":  # PADGEOM1: a vertex/end inside the other's area, else edge to edge
        for p, other in [(p, y) for p in _core_verts(x)] + [(p, x) for p in _core_verts(y)]:
            if _core_has(other, p):
                return 0.0, p
        return min((_seg_seg(s, e, c, d) for s, e in _core_edges(x) for c, d in _core_edges(y)), key=lambda v: v[0])
    if x[0] == "rect" and y[0] == "seg":
        x, y = y, x
    if x[0] == "seg":
        for p in (x[1], x[2]):
            if _inside(p, y[1]):
                return 0.0, p
        return min((_seg_seg(x[1], x[2], s, e) for s, e in _rect_edges(y[1])), key=lambda v: v[0])
    a, b = x[1], y[1]
    dx = max(a[0] - b[2], b[0] - a[2], 0); dy = max(a[1] - b[3], b[1] - a[3], 0)
    at = ((max(a[0], b[0]) + min(a[2], b[2])) / 2, (max(a[1], b[1]) + min(a[3], b[3])) / 2)
    return math.hypot(dx, dy), at


def _iu(nm):
    """MIXGAPS1 (CALIB17B live): a gap in whole internal units (2.54 nm); native shorts only at <= 0 units (a +2 nm
    gap = 1 unit is no short) and judges clearance on the same grid, so float noise never decides a row."""
    return round(nm / IU_NM)


def _units(nm, grid):
    """MIXGAPS1B (main ruling): a gap in whole steps of the coarser of the internal unit and the pull grid; a pull
    rounded to 10 nm cannot tell a +2 nm gap from a touch, so there the step is the pull grid (no tolerance)."""
    return _iu(nm) if grid <= IU_NM else round(nm / grid)


def _pull_grid(values):
    """The coarsest coordinate grid of the copper pulls (copper_ir DEFAULT_GRID_NM when a resource has none)."""
    grids = [r.get("grid_nm") or copper_ir.DEFAULT_GRID_NM for v in values for r in copper_ir._rows(v, "copper")
             if isinstance(r, dict)]
    return max(grids, default=copper_ir.DEFAULT_GRID_NM)


def _np_pad(a, b):
    """MIXGAPS1 (CALIB17B live, MixSig4L X3): a no-net Multi-Layer pad (NP pad with land) shorts every netted pad
    its copper overlaps (native "Pad on MultiLayer And Pad on TopLayer")."""
    return a["kind"] == "pad" and not a["net"] and not a["smd"] and b["kind"] == "pad" and bool(b["net"])


def _gap(i, j):
    dist, at = _core_dist(i["core"], j["core"])
    return dist - i["r"] - j["r"], at


def _arc_points(m):
    cx, cy = m["center_nm"]; rad = m["radius_nm"]
    sweep = ((m["end_angle_udeg"] - m["start_angle_udeg"]) % copper_ir.FULL_TURN_UDEG) or copper_ir.FULL_TURN_UDEG
    sweep_rad = math.radians(sweep / 1e6)
    step = 2 * math.acos(max(-1.0, 1 - SAGITTA_NM / rad)) if rad > SAGITTA_NM else math.pi / 2
    n = max(1, math.ceil(sweep_rad / step))
    a0 = math.radians(m["start_angle_udeg"] / 1e6)
    return [(round(cx + rad * math.cos(a0 + sweep_rad * k / n)), round(cy + rad * math.sin(a0 + sweep_rad * k / n)))
            for k in range(n + 1)]


# ---------------------------------------------------------------- inputs
def _load(path: str, what: str) -> tuple[Any, str]:
    p = Path(path)
    if not p.is_file():
        raise CopperCheckError("PATH_NOT_FOUND", f"{what}: file not found: {p.resolve()}")
    data = p.read_bytes()
    try:
        return json.loads(data), hashlib.sha256(data).hexdigest()
    except json.JSONDecodeError as exc:
        raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", f"{what} {p.name}: not JSON ({exc.msg})") from exc


def _mm(value: Any) -> int:
    return round(float(value) * NM)


#: PADNM1B: the pad/obstacle/pour resolution of a context without IU columns (4-decimal mm = 100 nm)
MM_COLUMN_RESOLUTION_NM = 100.0


def _iu_nm(value: dict[str, Any]) -> float | None:
    """PADNM1B: nanometres per IU of a routing.context 1.1.0 reply (its `iu_nm`), None for an older one."""
    v = value.get("iu_nm")
    return float(v) if isinstance(v, (int, float)) and not isinstance(v, bool) and v > 0 else None


def _exact(iu: Any, mm: Any, iu_nm: float | None) -> int:
    """PADNM1B: a context value in nm from its exact *_iu column when there is one, else from the mm column."""
    if iu_nm and isinstance(iu, int) and not isinstance(iu, bool):
        return round(iu * iu_nm)
    return _mm(mm)


def _col(row: dict[str, Any], key: str, iu_nm: float | None, iu_key: str | None = None) -> int:
    return _exact(row.get(iu_key or f"{key}_iu"), row[key], iu_nm)


def _int(v: Any) -> bool:
    return isinstance(v, int) and not isinstance(v, bool)


def _iu_box(xi: Any, yi: Any, sxi: Any, syi: Any, iu_nm: float | None) -> tuple[int, int, int, int] | None:
    """PADGEOM1B (u-r1128): a pad's edges in whole IU, centre_iu +- size_iu // 2 (an odd size rounds inward, as
    Altium's own pad edges), then nm; None without exact IU columns."""
    if not (iu_nm and all(_int(v) for v in (xi, yi, sxi, syi))):
        return None
    hx, hy = sxi // 2, syi // 2
    return round((xi - hx) * iu_nm), round((yi - hy) * iu_nm), round((xi + hx) * iu_nm), round((yi + hy) * iu_nm)


def _iu_own(oxi: Any, oyi: Any, iu_nm: float | None) -> tuple[float, float] | None:
    """PADGEOM1B (u-r1128): a pad's own size from its IU twins with whole-IU half-sizes (2 * (size_iu // 2))."""
    if not (iu_nm and _int(oxi) and _int(oyi) and oxi > 0 and oyi > 0):
        return None
    return 2 * (oxi // 2) * iu_nm, 2 * (oyi // 2) * iu_nm


def _rows(block: Any) -> list[dict[str, Any]]:
    if isinstance(block, dict) and "columns" in block:
        return [copper_ir.canonical_layers(dict(zip(block["columns"], row))) for row in block.get("rows", [])]
    return [copper_ir.canonical_layers(dict(row)) if isinstance(row, dict) else row for row in block or []]


#: top-level keys _context reads; a context with none of them is refused (never read as an empty context)
CONTEXT_KEYS = {"layers", "pads", "obstacles", "connections", "rule_enabled", "rules", "mask", "planes", "diff_pairs", "pours",
                "net_classes", "board_outline", "splits"}


def net_classes_of(values: Iterable[Any]) -> dict[str, list[str]]:
    """CLSCTX1: net class -> member nets from context replies or a --net-classes file. Accepted: ``net_classes`` as
    {class: [nets]} (what pcb.routing.context carries natively, CLSNATIVE1), a [class, nets] table or [{name, members}]
    rows; a design.pcb.pull reply's ``classes``
    (class_kind "net"; generated empty "All ..." classes skipped); each also inside an `etch job` envelope."""
    out: dict[str, list[str]] = {}

    def add(name: Any, members: Any) -> None:
        if isinstance(name, str) and name and isinstance(members, (list, tuple)):
            have = out.setdefault(name, [])
            have += [m for m in members if isinstance(m, str) and m and m not in have]

    for value in values:
        if not isinstance(value, dict):
            continue
        if isinstance(value.get("result"), dict):
            value = value["result"]
        block = value.get("net_classes")
        if isinstance(block, dict) and "columns" not in block:
            for name, members in block.items():
                add(name, members)
        elif block is not None:
            for row in _rows(block):
                add(row.get("class", row.get("name")), row.get("nets", row.get("members")))
        for row in value.get("classes") or [] if isinstance(value.get("classes"), list) else []:
            if isinstance(row, dict) and row.get("class_kind") == "net" and not row.get("generated"):
                add(row.get("name"), row.get("members"))
    return out


def net_class_states_of(values: Iterable[Any]) -> dict[str, bool]:
    """NETCLASSEN1: net class -> enabled, where the input says: routing.context ``net_classes_enabled`` {class: bool},
    ``enabled`` on [{name, members, enabled}] rows or a [class, nets, enabled] table, and design.pcb.pull ``classes``
    rows. A class with no stated (or a null) state is left out (read as enabled)."""
    out: dict[str, bool] = {}
    for value in values:
        if not isinstance(value, dict):
            continue
        if isinstance(value.get("result"), dict):
            value = value["result"]
        states = value.get("net_classes_enabled")
        if isinstance(states, dict):
            out.update({k: v for k, v in states.items() if isinstance(k, str) and isinstance(v, bool)})
        block = value.get("net_classes")
        rows = list(_rows(block)) if block is not None and not (isinstance(block, dict) and "columns" not in block) else []
        rows += [r for r in (value.get("classes") if isinstance(value.get("classes"), list) else [])
                 if isinstance(r, dict) and r.get("class_kind") == "net"]
        for row in rows:
            name = row.get("class", row.get("name")) if isinstance(row, dict) else None
            if isinstance(name, str) and isinstance(row.get("enabled"), bool):
                out[name] = row["enabled"]
    return out


def _context(values: list[Any]) -> dict[str, Any]:
    out: dict[str, Any] = {"pads": {}, "layers": [], "layer_ids": {}, "gaps": {}, "default_gap": None, "mask": {}, "planes": set(),
                           "pairs": [], "connections": [], "enabled": {}, "notes": [], "truncated": {}, "stack": [],
                           "plane_layers": [], "plane_nets": {}, "pour_layers": {}, "pour_shapes": {}, "pour_arc_dev": {}, "pour_unknown": set(), "vias": [],
                           "outline": None, "frames": [], "splits": {}, "pad_resolution_nm": None}
    for n, value in enumerate(values, 1):
        if not isinstance(value, dict):
            raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", "a context file must be a JSON object")
        if not CONTEXT_KEYS & set(value) and "result" in value and ("action" in value or "instance_id" in value):
            action = value.get("action") or "job"  # an `etch job` envelope: read its result, say so
            if value.get("status") != "succeeded" or value.get("error") or not isinstance(value.get("result"), dict):
                raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", f"context {n}: etch job envelope ({action}) "
                                       f"status {value.get('status')!r} without a result object; pass a succeeded one")
            value = value["result"]
            out["notes"].append(f"context {n}: etch job envelope ({action}) unwrapped; read its result")
        if not CONTEXT_KEYS & set(value):
            keys = ", ".join(sorted(CONTEXT_KEYS))
            raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", f"context {n}: no context block ({keys}); pass a "
                                   "pcb.routing.context or via-sites reply")
        paging = value.get("paging")
        if isinstance(paging, dict) and paging.get("truncated"):  # OFFCHK1-M1: a cut reply lacks pads (C1: 0 of 41)
            out["truncated"][f"context {n} paging"] = [paging.get("returned"), paging.get("total")]
            out["notes"].append(f"context {n}: truncated reply (paging.truncated): rows are missing and pads may be "
                                "known only as obstacle boxes; narrow it (nets, components) or read every page")
        for key in sorted(CONTEXT_KEYS):  # OFFCHK2B T1: a table cut at its row cap (total > rows) is incomplete
            block = value.get(key)
            if isinstance(block, dict) and "columns" in block and int(block.get("total") or 0) > len(block.get("rows") or []):
                out["truncated"][f"context {n} {key}"] = [len(block.get("rows") or []), int(block["total"])]
        unit = value.get("units", "mm")
        if unit != "mm":
            raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", f"context units {unit!r}: only mm contexts are read")
        _context_frame(out, n, value)
        for row in _rows(value.get("layers")):
            if row.get("kind") in ("signal", "plane") and row["name"] not in out["stack"]:
                out["stack"].append(row["name"])  # OFFCHK3: stack order, planes included (via span reach)
            if row.get("kind") == "plane" and row["name"] not in out["plane_layers"]:
                out["plane_layers"].append(row["name"])
            if row.get("kind") == "plane" and row.get("net"):  # PLANEAUTO1: the plane layer's own net (native readback)
                out["plane_nets"].setdefault(row["net"], set()).add(row["name"])
            if row.get("kind") == "signal" and row["name"] not in out["layers"]:
                out["layers"].append(row["name"])
            if row.get("kind") == "signal" and isinstance(row.get("layer_id"), int):
                out["layer_ids"][row["name"]] = row["layer_id"]
        iu_nm = _iu_nm(value)  # PADNM1B: 1.1.0 contexts carry exact IU columns; older ones round to 100 nm
        if any(value.get(k) for k in ("pads", "obstacles", "pours")):
            res = iu_nm or MM_COLUMN_RESOLUTION_NM
            out["pad_resolution_nm"] = max(out["pad_resolution_nm"] or 0, res)
        for row in _rows(value.get("pads")):
            sx, sy = _col(row, "size_x", iu_nm), _col(row, "size_y", iu_nm); x, y = _col(row, "x", iu_nm), _col(row, "y", iu_nm)
            corner = _col(row, "corner_radius_mm", iu_nm, "corner_radius_iu") if row.get("corner_radius_mm") else 0
            out["pads"][row["pad"]] = _pad(row["pad"], row.get("net"), row["layer"], x, y, sx, sy, row.get("shape"), corner,
                                           *_row_frame(row, sx, sy, iu_nm),
                                           box=_iu_box(row.get("x_iu"), row.get("y_iu"), row.get("size_x_iu"), row.get("size_y_iu"), iu_nm))
            if "hole_mm" in row and row["layer"] == "Multi-Layer" and row["hole_mm"]:
                out["pads"][row["pad"]]["drill"] = _pad_hole(row, x, y, iu_nm)
            if row.get("plated") is False and row.get("net") is None and not sx and not sy and row.get("hole_mm"):
                # CTXFIX1 R1 (CTXDRC1 native S: free.#2 vs X600.SH#1 no row): an unplated, no-net hole with pad size 0
                # has no copper: no Clearance/ShortCircuit rows, no pour gap; its hole stays for HoleToHoleClearance
                out["pads"][row["pad"]]["nocopper"] = True
            _pad_layers(out["pads"], row, x, y, iu_nm)
        sizes = {(ref.split(".")[0], p["size"]): p["shape"] for ref, p in out["pads"].items()}
        skewed = {(ref.split(".")[0], p["size"]) for ref, p in out["pads"].items() if _skew(p.get("rotation"))}
        obstacles = [row for row in _rows(value.get("obstacles")) if row.get("kind") == "pad"]
        seen: dict[str, int] = {}
        for row in obstacles:
            seen[row["ref"]] = seen.get(row["ref"], 0) + 1
        dup = {ref for ref, n in seen.items() if n > 1}; seen = {}
        for row in obstacles:
            ref = row["ref"]
            if ref in dup:  # a footprint with two same-named pads (two NPTHs): keep both, as the pads block does
                seen[ref] = seen.get(ref, 0) + 1; ref = f"{ref}#{seen[ref]}"
            if ref in out["pads"]:
                continue
            l, b, r, t = (_col(row, k, iu_nm) for k in ("l", "b", "r", "t"))
            out["pads"][ref] = _pad(ref, row.get("net"), row["layer"], (l + r) // 2, (b + t) // 2, r - l, t - b,
                                    _obstacle_shape(row, ref, r - l, t - b, sizes))
            if not _box_is_copper(row, ref, r - l, t - b, sizes) or (ref.split(".")[0], (r - l, t - b)) in skewed \
                    or (ref.split(".")[0], (t - b, r - l)) in skewed:  # PADGEOM1: a rotated pad's box is not its copper
                out["pads"][ref]["boxed"] = True  # only a bounding box: no Clearance or ShortCircuit rows from it (note)
        for row in _rows(value.get("obstacles")):  # PLANECLR1: other nets' vias (box only) for plane voids
            if row.get("kind") == "via" and row.get("net"):
                l, b, r, t = (_col(row, k, iu_nm) for k in ("l", "b", "r", "t")); at = ((l + r) // 2, (b + t) // 2)
                out["vias"].append({"kind": "via", "net": row["net"], "layer": row.get("layer") or "Multi-Layer",
                                    "core": ("seg", at, at), "r": (r - l) / 2, "span": None,
                                    "label": f"{row['net']}:via@{at[0] / NM:.3f},{at[1] / NM:.3f} (context box)"})
        for row in _rows(value.get("connections")):
            out["connections"].append((row["net"], row["from"], row["to"], (_mm(row["x1"]), _mm(row["y1"]))))
        enabled = value.get("rule_enabled")
        if isinstance(enabled, dict):
            out["enabled"].update({k: bool(v) for k, v in enabled.items()})
        rules = value.get("rules") or {}
        if isinstance(rules, list):  # via-sites reply: [{rule, gap}] board rules without a net column
            board = [r for r in rules if isinstance(r, dict) and r.get("rule") == "Clearance" and "gap" in r]
            if board and out["default_gap"] is None:
                out["default_gap"] = _mm(board[0]["gap"])
            rules = {}
        clear = _rows(rules.get("clearance"))
        for row in clear:
            out["gaps"][row["net"]] = _mm(row["gap"])
        if clear and len({row.get("rule") for row in clear}) == 1:  # one rule for every listed net: the board rule
            out["default_gap"] = _mm(clear[0]["gap"])
        if isinstance(value.get("mask"), dict):
            out["mask"].update(value["mask"])
        out["planes"].update(value.get("planes") or [])
        for row in _rows(value.get("pours")):  # PLANEAUTO1: poured polygon copper per net and layer
            if row.get("net") and row.get("layer"):
                out["pour_layers"].setdefault(row["net"], set()).add(row["layer"])
                # POURJOIN1B: several pours of one net on one layer add their pieces (unknown if any is unknown)
                key, got = (row["net"], row["layer"]), _pour_shapes(row, iu_nm)
                old = out["pour_shapes"].get(key, [])
                out["pour_shapes"][key] = None if got is None or old is None else old + got
                # POURSTALE1D: the pour's own Arc Approximation when the context lists it (None = not listed)
                dev = row.get("arc_approximation_nm")
                out["pour_arc_dev"].setdefault(key, []).append(
                    int(dev) if isinstance(dev, (int, float)) and not isinstance(dev, bool) and dev > 0 else None)
        for row in _rows(value.get("splits")):  # SPLITPLANE1: split-plane regions (net + outline) per plane layer
            ring = [(_mm(x), _mm(y)) for x, y in row.get("points") or []]
            if row.get("layer") and len(ring) >= 3:
                area = abs(sum(ax * by - bx * ay for (ax, ay), (bx, by) in zip(ring, ring[1:] + ring[:1]))) / 2
                out["splits"].setdefault(row["layer"], []).append((row.get("net") or None, ring, area))
        out["pairs"] += [tuple(p) for p in value.get("diff_pairs") or []]
        if isinstance(value.get("board_outline"), dict):  # OUTLINECTX1: a later context's outline wins
            out["outline"] = _outline(value["board_outline"])
    stated = {(f, o) for f, o in out["frames"] if f is not None}
    if len({o for _, o in stated} | ({(0, 0)} if any(f is None for f, _ in out["frames"]) else set())) > 1:
        raise CopperCheckError("COPPER_FRAME_MISMATCH", "context files place pads in different frames (board origins "
                               + ", ".join(sorted(f"{f} {o[0] / NM:g},{o[1] / NM:g} mm" for f, o in stated))
                               + "); pass contexts of one board read in one frame")
    board = sorted(o for f, o in stated if f == "board")
    out["origin"] = board[0] if board else (0, 0)  # pull copper minus this = the context's frame
    out["frame"] = "board" if board else "absolute"
    out["frame_assumed"] = not stated and bool(out["frames"])
    return out


def _outline(block):
    """OUTLINECTX1: a routing-context board_outline block -> {edges: [(a, b, where)], rings: [(where, ring, hole)],
    complete, notes}. outer = Altium's outline segments (a line row is a vertex; an arc row runs from its vertex along
    the arc); cutouts = region contour rings, already polygonized by Altium. Lengths in nm, board frame."""
    notes = [str(n) for n in block.get("notes") or []]
    edges, rings = [], []
    outer = block.get("outer")
    if isinstance(outer, list) and outer:
        pts = []
        for seg in outer:
            if seg.get("kind") == "arc":
                arc = _arc_points(seg)
                # the arc row's vertex is its start point: keep the chord points in the order that starts there
                v = tuple(seg["vertex_nm"])
                if math.dist(arc[-1], v) < math.dist(arc[0], v):
                    arc.reverse()
                pts += [tuple(v)] + arc[1:]
            else:
                pts.append(tuple(seg["vertex_nm"]))
        rings.append(("board outline", pts, False))
    elif "outer" in block:
        notes.append("outer contour not read")
    for k, cut in enumerate(block.get("cutouts") or []):
        where = f"cutout {cut.get('unique_id') or k + 1}"
        for ring in cut.get("rings") or []:
            pts = [tuple(p) for p in ring.get("points_nm") or [] if p and None not in p]
            if len(pts) >= 3:
                rings.append((where, pts, bool(ring.get("hole"))))
    for where, pts, _hole in rings:
        edges += [(pts[i], pts[(i + 1) % len(pts)], where) for i in range(len(pts)) if pts[i] != pts[(i + 1) % len(pts)]]
    complete = bool(block.get("complete", True)) and bool(rings) and rings[0][0] == "board outline"
    return {"edges": edges, "rings": rings, "complete": complete, "notes": notes}


def _pour_arc_fans(ring, corners, dev):
    """OUTLINEARC1: {edge index: [(corner, true radius nm)]} for runs of pour ring edges that list a clearance ARC
    around an outline corner. The pour keeps its gap to a convex outline corner as an arc centred on the corner; the
    host lists it as short edges whose foot (closest point to the corner) lies inside the edge and whose vertices stand
    at most `dev` (the pour's Arc Approximation, fallback POUR_ARC_DEV_NM = 12.7 um) beyond the foot: tangent edges
    (vertices outside, feet on the arc up to the 100 nm vertex grid: OUTLINECTXLIVE1B C1 GND Bottom vs cutout corner,
    feet 249.962 um, vertices 254.857 um, native none at 0.25 mm) or chords (vertices on the arc). The true arc radius
    is the largest distance of the run and its two neighbour edges to the corner (the arc's tangent or vertex ends);
    it is never more than `dev` beyond the run's feet."""
    n, out = len(ring), {}
    for q in corners:
        fan = []
        for i in range(n):
            a, b = ring[i], ring[(i + 1) % n]
            foot = _pt_seg(q, a, b)[0]
            ra, rb = math.hypot(a[0] - q[0], a[1] - q[1]), math.hypot(b[0] - q[0], b[1] - q[1])
            if foot < min(ra, rb) - 1 and max(ra, rb) - foot <= dev:
                fan.append(i)
        if not fan or len(fan) == n:
            continue
        runs, cur = [], [fan[0]]
        for i in fan[1:]:
            if i == cur[-1] + 1:
                cur.append(i)
            else:
                runs.append(cur); cur = [i]
        runs.append(cur)
        if len(runs) > 1 and runs[0][0] == 0 and runs[-1][-1] == n - 1:  # cyclic run across the ring start
            runs[0] = runs.pop() + runs[0]
        for run in runs:
            ks = run + [(run[0] - 1) % n, (run[-1] + 1) % n]
            rad = max(_pt_seg(q, ring[k], ring[(k + 1) % n])[0] for k in ks)
            for k in run:
                out.setdefault(k, []).append((q, rad))
    return out


def _outline_rows(allx, shapes, outline, rule_set, dev_of=None):
    """OUTLINECTX1: BoardOutlineClearance rows. Each copper object (track/arc chord, via, pad, poured region edge) is
    judged by its highest-priority BoardOutlineClearance rule (unary scope, like native): its copper edge closer than
    GAP to an outline or cutout edge is a row; copper outside the board or inside a cutout is a row with measured 0.
    OUTLINEARC1: a poured edge that lists the pour's clearance arc around an outline corner (_pour_arc_fans) is
    measured to the true arc when the corner is its closest outline point; `dev_of(net, layer)` -> (Arc
    Approximation nm, source), default _pour_arc_dev fallback 12.7 um. -> (rows, undecided)."""
    rows, undecided = [], []
    edges = outline["edges"]
    if not edges:
        return rows, undecided
    boxes = [(min(a[0], b[0]), min(a[1], b[1]), max(a[0], b[0]), max(a[1], b[1])) for a, b, _w in edges]
    outer = [r for w, r, h in outline["rings"] if w == "board outline"]
    cuts = [r for w, r, h in outline["rings"] if w != "board outline" and not h]
    reach = rule_set.max_nm("BoardOutlineClearance", "GAP")
    objs = list(allx)
    corners = [q for _w, ring, _h in outline["rings"] for q in ring]
    for (net, layer), pieces in sorted(shapes.items()):  # poured region edges (r = 0) as copper too
        dev, dev_src = dev_of(net, layer) if dev_of else _pour_arc_dev({}, (net, layer))
        for n, (outs, holes) in enumerate(pieces or []):
            for ring in outs + holes:
                rb = _ring_box(ring)
                near = [q for q in corners if rb[0] - reach - dev <= q[0] <= rb[2] + reach + dev
                        and rb[1] - reach - dev <= q[1] <= rb[3] + reach + dev]
                fans = _pour_arc_fans(ring, near, dev) if near else {}
                for i in range(len(ring)):
                    objs.append({"kind": "pour", "net": net, "layer": layer, "r": 0,
                                 "arc_fan": fans.get(i), "arc_dev": (dev, dev_src),
                                 "core": ("seg", ring[i], ring[(i + 1) % len(ring)]),
                                 "label": f"{net}:pour@{layer}#{n}", "o": {"net": net, "kind": "pour", "layers": [layer],
                                                                          "in_polygon": True, "component": None,
                                                                          "net_classes": []}})
    for it in objs:
        if it.get("part_of") or "o" not in it:
            continue
        rule, blocker = rule_set.pick_open("BoardOutlineClearance", it["o"])
        if rule is None and blocker is None:
            continue
        need = rule.nm("GAP") if rule is not None and "GAP" in rule.values else (_gap_of_rule(blocker) or reach)
        l, b, r, t = _bbox(it)
        best = None
        for (a, e, where), box in zip(edges, boxes):
            if box[0] > r + need or box[2] < l - need or box[1] > t + need or box[3] < b - need:
                continue
            dist, at = _core_dist(it["core"], ("seg", a, e))
            gap = dist - it["r"]
            if best is None or gap < best[0]:
                best = (gap, at, where)
        arc_extra = {}
        if best is not None and it.get("arc_fan"):  # OUTLINEARC1: the closest outline point is the arc's corner
            for q, rad in it["arc_fan"]:
                foot = _pt_seg(q, it["core"][1], it["core"][2])[0]
                if abs(foot - best[0]) <= 1 and rad > best[0]:
                    best = (rad, best[1], best[2])
                    arc_extra = {"arc_approx_nm": it["arc_dev"][0], "arc_approx_source": it["arc_dev"][1]}
        c = it["core"]
        centre = _core_centre(c)
        if outer and not any(_in_ring(centre, ring) for ring in outer):
            best = (0, centre, "outside board outline")
        elif any(_in_ring(centre, ring) for ring in cuts):
            best = (0, centre, "inside cutout")
        if best is None or best[0] >= need:
            continue
        row = _row("BoardOutlineClearance", [it["net"]], [it["label"], best[2]], best[1], max(0, best[0]), need,
                   **_named(rule), **arc_extra)
        if blocker is not None:  # PRIOOPEN1: a higher-priority unresolved rule may judge it instead
            undecided.append(dict(row, unresolved_rule=blocker.name))
        else:
            rows.append(row)
    return _merge_samples(rows), _merge_samples(undecided)


GEOMETRY_KEYS = ("pads", "obstacles", "connections", "pours")


def _context_frame(out, n, value):
    """ORIGIN1: the frame of a context's geometry. pcb.routing.context is in the board frame (frame "board",
    board_origin_nm); members pull copper is absolute nm. A board frame without its origin cannot be reconciled."""
    if not any(_rows(value.get(k)) for k in GEOMETRY_KEYS):
        return  # rules/mask only (via-sites): no coordinates read
    frame = value.get("frame")
    if frame is None:
        out["frames"].append((None, (0, 0)))  # older or hand-made context: read in the copper frame (frame_assumed)
        return
    origin = value.get("board_origin_nm")
    if frame == "absolute":  # already absolute: no shift, whatever origin it names
        out["frames"].append(("absolute", (0, 0)))
        return
    if frame != "board" or not (isinstance(origin, (list, tuple)) and len(origin) == 2
                                and all(isinstance(c, (int, float)) and not isinstance(c, bool) for c in origin)):
        raise CopperCheckError("COPPER_FRAME_UNKNOWN", f"context {n}: frame {frame!r} with board_origin_nm "
                               f"{origin!r}; the pull copper is absolute, so a board-frame context needs its "
                               "board_origin_nm [x, y] (pcb.routing.context carries it)")
    out["frames"].append(("board", (round(origin[0]), round(origin[1]))))


def _to_frame(m, origin):
    """ORIGIN1: one pull member moved from absolute nm into the context frame (origin subtracted)."""
    if origin == (0, 0):
        return m
    m = dict(m)
    for key in ("start_nm", "end_nm", "at_nm", "center_nm"):
        if isinstance(m.get(key), (list, tuple)) and len(m[key]) == 2:
            m[key] = [m[key][0] - origin[0], m[key][1] - origin[1]]
    return m
def _split_at(regions, p):
    """SPLITPLANE1: index of the smallest split region (outline) containing point p, None when none does (native: the
    region a drilled object sits in decides its plane net on that layer; regions nest, the remainder region is larger)."""
    got = [(area, k) for k, (_net, ring, area) in enumerate(regions) if _in_ring(p, ring)]
    return min(got)[1] if got else None


def _pour_shapes(row, iu_nm=None):
    """POURJOIN1: a pours row's poured region pieces as [(outer rings, hole rings)] in nm, or None when coverage is
    unknown: no `shapes` column (an older context), a contour the host could not read (null), or a pour with pieces
    but no region piece (hatched: track pieces only)."""
    shapes = row.get("shapes")
    if not isinstance(shapes, list) or (not shapes and row.get("pieces")):
        return None
    out = []
    for piece in shapes:
        rings = [(bool(c.get("hole")), _ring(c, iu_nm)) for c in piece]
        out.append(([r for h, r in rings if not h and len(r) >= 3], [r for h, r in rings if h and len(r) >= 3]))
    return out


def _in_ring(p, ring):
    inside = False
    for (ax, ay), (bx, by) in zip(ring, ring[1:] + ring[:1]):
        if (ay > p[1]) != (by > p[1]) and p[0] < ax + (p[1] - ay) * (bx - ax) / (by - ay):
            inside = not inside
    return inside


def _ring_gap(p, ring):
    return min(_pt_seg(p, a, b)[0] for a, b in zip(ring, ring[1:] + ring[:1]))


def _pour_covers(shapes, p, r):
    """POURJOIN1: a poured piece covers the via/pad centre p (outside its holes), or its edge comes within the
    object's radius r (the copper overlaps the piece): the pour connects it there."""
    return bool(_pour_pieces(shapes, p, p, r))


def _seg_ring_gap(a, b, ring):
    return min(_seg_seg(a, b, c, d)[0] for c, d in zip(ring, ring[1:] + ring[:1]))


def _inside_piece(p, piece):
    outers, holes = piece
    return any(_in_ring(p, ring) for ring in outers) and not any(_in_ring(p, h) for h in holes)


def _piece_groups(shapes):
    """POURJOIN1B: the host lists a pour as region pieces that may abut (CALIB9A C2 Bottom: 29 pieces, many sharing an
    edge); one copper island = the pieces that touch or overlap. Returns the island id of each piece."""
    group = list(range(len(shapes)))

    def find(k):
        while group[k] != k:
            group[k] = group[group[k]]; k = group[k]
        return k
    boxes = []
    for outers, _ in shapes:
        pts = [q for ring in outers for q in ring]
        boxes.append((min(q[0] for q in pts), min(q[1] for q in pts), max(q[0] for q in pts), max(q[1] for q in pts))
                     if pts else None)
    for i in range(len(shapes)):
        for j in range(i + 1, len(shapes)):
            A, B = boxes[i], boxes[j]
            if A is None or B is None or A[2] + TOUCH_NM < B[0] or B[2] + TOUCH_NM < A[0] \
                    or A[3] + TOUCH_NM < B[1] or B[3] + TOUCH_NM < A[1] or find(i) == find(j):
                continue
            if any(min(_seg_seg(p, q, u, w)[0] for u, w in zip(rb, rb[1:] + rb[:1])) <= TOUCH_NM
                   for ra in shapes[i][0] for rb in shapes[j][0] for p, q in zip(ra, ra[1:] + ra[:1])) \
                    or _inside_piece(shapes[i][0][0][0], shapes[j]) or _inside_piece(shapes[j][0][0][0], shapes[i]):
                group[find(j)] = find(i)
    return [find(k) for k in range(len(shapes))]


def _island(cache, key, shapes, i):
    if key not in cache:
        cache[key] = _piece_groups(shapes)
    return cache[key][i]


def _pour_pieces(shapes, a, b, r):
    """POURJOIN1B: indices of the poured pieces the copper segment a-b (half-width r; a point for a via/pad) touches:
    a piece edge within r, or an end inside the piece and not deep inside one of its holes."""
    lo = (min(a[0], b[0]) - r, min(a[1], b[1]) - r); hi = (max(a[0], b[0]) + r, max(a[1], b[1]) + r)
    out = set()
    for k, (outers, holes) in enumerate(shapes):
        for ring in outers:
            xs = [q[0] for q in ring]; ys = [q[1] for q in ring]
            if max(xs) < lo[0] or min(xs) > hi[0] or max(ys) < lo[1] or min(ys) > hi[1]:
                continue
            if _seg_ring_gap(a, b, ring) <= r or any(
                    _in_ring(p, ring) and not any(_in_ring(p, h) and _seg_ring_gap(a, b, h) > r for h in holes)
                    for p in (a, b)):
                out.add(k)
                break
    return out


def _pour_pieces_core(shapes, core, r):
    """PADGEOM1 (POURJOIN by area, FINEPULLX2): the poured pieces a pad's or via's copper (core + radius r) touches: a
    core edge within r of a piece outline (a thermal spoke reaching the pad's edge), a core point inside the piece and
    not inside a hole the core keeps clear of by more than r, or a piece lying inside the pad. Before, a pad joined
    only where a piece covered its centre point (a spoke-only joined SMD rect pad stayed an island)."""
    if core[0] == "seg":
        return _pour_pieces(shapes, core[1], core[2], r)
    lo, hi = _core_box(core)[:2], _core_box(core)[2:]
    edges = _core_edges(core); pts = _core_points(core)
    out = set()
    for k, (outers, holes) in enumerate(shapes):
        for ring in outers:
            xs = [q[0] for q in ring]; ys = [q[1] for q in ring]
            if max(xs) < lo[0] - r or min(xs) > hi[0] + r or max(ys) < lo[1] - r or min(ys) > hi[1] + r:
                continue
            if min(_seg_ring_gap(s, e, ring) for s, e in edges) <= r or _core_has(core, ring[0]) or any(
                    _in_ring(p, ring) and not any(
                        _in_ring(p, h) and min(_seg_ring_gap(s, e, h) for s, e in edges) > r for h in holes)
                    for p in pts):
                out.add(k)
                break
    return out


def _ring(contour, iu_nm=None):
    """A pour contour's points in nm: `points_iu` (exact, PADNM1B) when it matches `points`, else the mm points."""
    pts, exact = contour.get("points") or [], contour.get("points_iu")
    if iu_nm and isinstance(exact, list) and len(exact) == len(pts):
        return [(_exact(xi, x, iu_nm), _exact(yi, y, iu_nm)) for (x, y), (xi, yi) in zip(pts, exact)]
    return [(_mm(x), _mm(y)) for x, y in pts]


def _pad_hole(row, x, y, iu_nm=None):
    """The drilled hole of a through-hole pad row as a core + radius (nm): a point for a round (or square) hole, a
    segment for a slot (hole_width_mm its length, along pad rotation + hole_rotation_deg)."""
    d = _col(row, "hole_mm", iu_nm, "hole_iu"); half = 0.0
    if row.get("hole_shape") == "slot" and row.get("hole_width_mm"):
        half = max(0, _col(row, "hole_width_mm", iu_nm, "hole_width_iu") - d) / 2
    ang = math.radians((row.get("rotation") or 0) + (row.get("hole_rotation_deg") or 0))
    dx, dy = round(half * math.cos(ang)), round(half * math.sin(ang))
    slot = row.get("hole_shape") == "slot" and row.get("hole_width_mm")  # HOLESIZE1B: d, slot length, shape
    return {"core": ("seg", (x - dx, y - dy), (x + dx, y + dy)), "r": d / 2, "d": d, "shape": row.get("hole_shape"),
            "len": _col(row, "hole_width_mm", iu_nm, "hole_width_iu") if slot else None}


def _mil(iu):
    """HOLESIZE1B: a length in Altium internal units (1/10000 mil) as native's message text: mil, 3 decimals, trimmed."""
    return f"{iu / 10000:.3f}".rstrip("0").rstrip(".") + "mil"


def _pct(v):
    return f"{v:.3f}".rstrip("0").rstrip(".") + "%"


def _hole_sizes(allx, rule_set):
    """HOLESIZE1B (HOLESIZEFIX1 live, par4 M copy, native DRC 65d2ec52): HoleSize per drilled pad and via, judged by
    the highest-priority matching rule only (F11). Compared in whole internal units: a row when the hole is above
    max or below min, equality passes (F6); a slot by its length against max (F7); percent mode (ABSOLUTEVALUES
    FALSE) = hole / pad size, proven on round pads only (F8); via holes from the pull (F9). Objects native never
    showed are counted in coverage (unprovable), not undecided: a non-round pad or a via under a percent rule, a
    square hole, a slot whose width is below min. -> (rows, undecided, coverage block)."""
    rows, undecided = [], []
    unprov: dict[str, list[str]] = {}
    checked = {"pads": 0, "vias": 0}
    iu = lambda nm: round(nm / IU_NM)
    for it in allx:
        if it["kind"] == "via":
            d, length, shape = 2 * it["hole"], None, "round"
        elif it["kind"] == "pad" and "drill" in it:
            d, length, shape = it["drill"]["d"], it["drill"]["len"], it["drill"]["shape"] or "round"
        else:
            continue
        rule, blocker = rule_set.pick_open("HoleSize", it["o"])
        if rule is None:
            continue
        at = _centre(it)
        base = dict(rule=rule.name, layer="Multi-Layer")
        absolute = str(rule.values.get("ABSOLUTEVALUES", "TRUE")).upper() != "FALSE"
        why = None
        if shape == "square":
            why = "square_hole"
        elif not absolute and (it["kind"] == "via" or it["shape"] != "round" or it["size"][0] != it["size"][1] or length):
            why = "percent_non_round_pad" if it["kind"] == "pad" else "percent_via"
        elif absolute and length and iu(d) < iu(rule.nm("MINLIMIT")):
            why = "slot_below_min"
        if why:
            unprov.setdefault(why, []).append(it["label"]); continue
        checked["vias" if it["kind"] == "via" else "pads"] += 1
        got = None
        if absolute:
            v, hi, lo = iu(length or d), iu(rule.nm("MAXLIMIT")), iu(rule.nm("MINLIMIT"))
            if v > hi:
                got = _row("HoleSize", [it["net"]], [it["label"]], at, length or d, rule.nm("MAXLIMIT"),
                           limit="max", detail=f"{_mil(v)} > {_mil(hi)}", **base)
            elif (length is None and v < lo):
                got = _row("HoleSize", [it["net"]], [it["label"]], at, d, rule.nm("MINLIMIT"),
                           limit="min", detail=f"{_mil(v)} < {_mil(lo)}", **base)
        else:
            v = iu(d) * 100 / iu(it["size"][0])
            hi, lo = float(rule.values.get("MAXPERCENT") or 100), float(rule.values.get("MINPERCENT") or 0)
            if v > hi + 1e-9 or v < lo - 1e-9:
                lim, req = ("max", hi) if v > hi else ("min", lo)
                got = _row("HoleSize", [it["net"]], [it["label"]], at, d, None, limit=lim, measured_pct=round(v, 3),
                           required_pct=req, detail=f"{_pct(v)} {'>' if lim == 'max' else '<'} {_pct(req)}", **base)
        if got is not None:
            (undecided if blocker is not None else rows).append(dict(got, unresolved_rule=blocker.name)
                                                                if blocker is not None else got)
    n_un = sum(len(v) for v in unprov.values())
    cov = {"checked": checked, "rows": len(rows), "unprovable": {k: len(v) for k, v in sorted(unprov.items())},
           "vias_without_hole": 0,
           "summary": f"hole size: {checked['pads']} pads + {checked['vias']} vias judged, {len(rows)} rows"
                      + (f", {n_un} not provable offline (coverage.hole_size.unprovable)" if n_un else "")}
    note = None
    if n_un:
        note = ("HoleSize: " + "; ".join(f"{k} {len(v)} ({', '.join(sorted(v)[:5])}{', ...' if len(v) > 5 else ''})"
                                         for k, v in sorted(unprov.items()))
                + ": no native evidence for these, no row either way (native DRC decides)")
    return rows, undecided, cov, note


def _hole(it):
    """A via's or a through-hole pad's hole as {core, r}, or None (an SMD pad, a pad without hole_mm)."""
    return {"core": it["core"], "r": it["hole"]} if it["kind"] == "via" else it.get("drill")


def _obstacle_shape(row, ref, sx, sy, sizes):
    """Obstacle rows are bounding boxes: the row's own shape, else the shape of a same-size pad of the same
    footprint in the pads block, else round for a square no-net drilled pad (an NPTH hole), else rect."""
    if row.get("shape"):
        return row["shape"]
    comp = ref.split(".")[0]
    shape = sizes.get((comp, (sx, sy))) or sizes.get((comp, (sy, sx)))
    if shape:
        return shape
    if row.get("net") is None and row["layer"] == "Multi-Layer" and sx == sy:
        return "round"
    return "rect"


def _box_is_copper(row, ref, sx, sy, sizes):
    """An obstacle row is the pad's copper only for a single-layer (SMD) pad whose shape is known (the row's own, or
    a same-size pad of the same footprint in the pads block): its bounding box is then the copper extent. A
    Multi-Layer row (a through-hole pad, an NPTH hole) is the box over all layers, larger than the copper."""
    if row["layer"] == "Multi-Layer":
        return False
    comp = ref.split(".")[0]
    return bool(row.get("shape") or sizes.get((comp, (sx, sy))) or sizes.get((comp, (sy, sx))))


def _row_frame(row, sx, sy, iu_nm=None):
    """PADGEOM1: (own size nm, rotation) of a pads-block row: pad_size_x/pad_size_y (routing context 1.2.0; exact
    pad_size_x_iu/pad_size_y_iu preferred), else
    solved from the board-axis box (_own_size); None for an orthogonal pad (its box is its copper)."""
    rot = row.get("rotation") or 0
    if not _skew(rot):
        return None, rot
    if row.get("pad_size_x") and row.get("pad_size_y"):
        own = _iu_own(row.get("pad_size_x_iu"), row.get("pad_size_y_iu"), iu_nm)
        return own or (_col(row, "pad_size_x", iu_nm), _col(row, "pad_size_y", iu_nm)), rot
    return _own_size(sx, sy, rot, row.get("shape")), rot


def _pad_layers(pads, row, x, y, iu_nm=None):
    """OFFCHK2A: a pad row's `layers` column lists the copper layers whose pad differs from the top columns
    ([layer, size_x, size_y, shape, corner_radius_mm, removed]): the base item leaves those layers out ("except") and each
    differing layer that has copper gets its own item (same label, no drill; joined to the base pad for connectivity)."""
    ref = row["pad"]; base = pads[ref]
    entries = row.get("layers") or []
    exact = row.get("layers_iu") if isinstance(row.get("layers_iu"), list) and len(row["layers_iu"]) == len(entries) else None
    for i, entry in enumerate(entries):
        layer, sx, sy, shape, corner, removed = entry[:6]
        box = _iu_box(row.get("x_iu"), row.get("y_iu"), *(exact[i][:2] if exact is not None else (None, None)), iu_nm)
        if exact is not None:  # PADNM1B: [size_x_iu, size_y_iu, corner_radius_iu] parallel to `layers`
            sxi, syi, ci = exact[i][:3]
            sx, sy = _exact(sxi, sx, iu_nm) / NM, _exact(syi, sy, iu_nm) / NM
            corner = _exact(ci, corner, iu_nm) / NM if corner else corner
        base.setdefault("except", set()).add(layer)
        if removed:
            continue
        if len(entry) >= 8 and entry[6] and entry[7]:  # PADGEOM1B: own size in 1.2.0 entries (IU twins at [3:5])
            ox, oy = exact[i][3:5] if exact is not None and len(exact[i]) >= 5 else (None, None)
            own = _iu_own(ox, oy, iu_nm) or (_exact(ox, entry[6], iu_nm), _exact(oy, entry[7], iu_nm))
        else:
            own = _own_size(_mm(sx), _mm(sy), row.get("rotation"), shape)
        item = _pad(ref, row.get("net"), layer, x, y, _mm(sx), _mm(sy), shape, _mm(corner) if corner else 0, own,
                    row.get("rotation") or 0, box=box)
        item["smd"] = base["smd"]; item["part_of"] = ref
        pads[f"{ref}@{layer}"] = item


def _skew(rot):
    """PADGEOM1: a pad rotation that is not a multiple of 90 deg (its board-axis box is not its copper)."""
    m = (rot or 0) % 90
    return min(m, 90 - m) > 1e-6


def _own_size(sx, sy, rot, shape):
    """PADGEOM1: the pad's own (unrotated) size (nm) for a context row without pad_size_x/pad_size_y (routing context
    < 1.1.0 lists only the rotated pad's board-axis box). A rect box w x h at angle t solves w = a|cos| + b|sin|,
    h = a|sin| + b|cos|; a near-square box at ~45 deg (or any square box) reads as a square pad; a round pad is its
    box when square; else None (ambiguous: the box stays)."""
    t = math.radians(rot or 0); c, s = abs(math.cos(t)), abs(math.sin(t))
    if shape in ("round", "oval", "rounded"):
        return (sx, sy) if abs(sx - sy) <= 200 else None
    det = c * c - s * s
    if abs(det) > 0.2:
        a, b = (sx * c - sy * s) / det, (sy * c - sx * s) / det
        if a > 0 and b > 0:
            return (round(a), round(b))
    if abs(sx - sy) <= 200:
        side = round((sx + sy) / 2 / (c + s))
        return (side, side)
    return None


def _pad(ref, net, layer, x, y, sx, sy, shape, corner=0, own=None, rot=0.0, box=None):
    if own and _skew(rot):  # PADGEOM1: the pad's own shape turned by its rotation, not its board-axis box
        t = math.radians(rot); c, s = math.cos(t), math.sin(t); ox, oy = own
        if shape in ("round", "oval", "rounded"):  # a stadium along its own long side
            r = min(ox, oy) / 2; h = max(0, max(ox, oy) - min(ox, oy)) / 2
            ux, uy = (c, s) if ox >= oy else (-s, c)
            core = ("seg", (round(x - h * ux), round(y - h * uy)), (round(x + h * ux), round(y + h * uy)))
        else:
            r = float(min(corner, min(ox, oy) / 2)) if corner and corner > 0 else 0.0
            hx, hy = ox / 2 - r, oy / 2 - r
            core = ("poly", tuple((x + c * px - s * py, y + s * px + c * py)
                                  for px, py in ((-hx, -hy), (hx, -hy), (hx, hy), (-hx, hy))))
            shape = "roundrect" if r else shape
        return {"kind": "pad", "net": net, "layer": layer, "core": core, "r": r, "label": ref,
                "smd": layer != "Multi-Layer", "size": (sx, sy), "shape": shape, "rotation": rot}
    if box is not None:  # PADGEOM1B (u-r1128): whole-IU edges (l, b, r, t) from an IU context
        lo_x, lo_y, hi_x, hi_y = box; w, h = hi_x - lo_x, hi_y - lo_y
        if shape in ("round", "oval", "rounded"):
            r = min(w, h) / 2
            core = ("seg", (lo_x + r, (lo_y + hi_y) / 2), (hi_x - r, (lo_y + hi_y) / 2)) if w >= h else \
                ("seg", ((lo_x + hi_x) / 2, lo_y + r), ((lo_x + hi_x) / 2, hi_y - r))
        elif corner and corner > 0:
            r = float(min(corner, min(w, h) // 2)); k = int(r)
            core = ("rect", (lo_x + k, lo_y + k, hi_x - k, hi_y - k)); shape = "roundrect"
        else:
            r = 0.0; core = ("rect", box)
        return {"kind": "pad", "net": net, "layer": layer, "core": core, "r": r, "label": ref, "smd": layer != "Multi-Layer",
                "size": (sx, sy), "shape": shape}
    if shape in ("round", "oval", "rounded") :  # board-frame sizes: a stadium along the long side
        r = min(sx, sy) / 2; dx = max(0, sx - sy) // 2; dy = max(0, sy - sx) // 2
        core = ("seg", (x - dx, y - dy), (x + dx, y + dy))
    elif corner and corner > 0:  # OFFCHK2A roundrect: the rect shrunk by the corner radius, plus r = corner
        r = float(min(corner, min(sx, sy) // 2)); k = int(r)
        core = ("rect", (x - sx // 2 + k, y - sy // 2 + k, x + sx // 2 - k, y + sy // 2 - k))
        shape = "roundrect"
    else:
        r = 0.0; core = ("rect", (x - sx // 2, y - sy // 2, x + sx // 2, y + sy // 2))
    return {"kind": "pad", "net": net, "layer": layer, "core": core, "r": r, "label": ref, "smd": layer != "Multi-Layer",
            "size": (sx, sy), "shape": shape}


def _copper(values: list[Any], nets: set[str] | None, origin=(0, 0)) -> dict[str, list[dict[str, Any]]]:
    by_net: dict[str, list[dict[str, Any]]] = {}
    for value in values:
        try:
            resources = copper_ir._rows(value, "copper")
        except ValueError as exc:
            raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", f"copper input: {exc}") from exc
        for res in resources:
            if "members" not in res:
                raise CopperCheckError("COPPER_PULL_SUMMARY_ONLY", f"copper resource {res.get('net')} has no members; "
                                       "pull again with --members")
            if nets is None or res["net"] in nets:
                by_net[res["net"]] = [_to_frame(m, origin) for m in res["members"]]
    return by_net


def _items(by_net, layers):
    items = []
    for net, members in sorted(by_net.items()):
        for k, m in enumerate(members):
            kind = m.get("kind")
            poly = m.get("owner") == "polygon" or m.get("skipped") == "polygon_owned" or m.get("in_polygon") is True
            if kind == "track":
                items.append({"kind": "track", "net": net, "layer": m["layer"], "r": m["width_nm"] / 2,
                              "core": ("seg", tuple(m["start_nm"]), tuple(m["end_nm"])), "label": f"{net}:track#{k}",
                              "in_polygon": poly})
            elif kind == "arc":
                pts = _arc_points(m)
                for i in range(len(pts) - 1):
                    items.append({"kind": "arc", "net": net, "layer": m["layer"], "r": m["width_nm"] / 2,
                                  "core": ("seg", pts[i], pts[i + 1]), "label": f"{net}:arc#{k}",
                                  "in_polygon": poly, "arc": (m, pts)})
            elif kind == "via":
                at = tuple(m["at_nm"]); span = _span(layers, m.get("start_layer"), m.get("stop_layer"))
                items.append({"kind": "via", "net": net, "layers": span, "r": m["diameter_nm"] / 2,
                              "span": (m.get("start_layer"), m.get("stop_layer")),
                              "hole": m["hole_diameter_nm"] / 2, "core": ("seg", at, at),
                              "tent": (bool(m.get("tent_top")), bool(m.get("tent_bottom"))),
                              "label": f"{net}:via@{at[0] / NM:.3f},{at[1] / NM:.3f}"})
    return items


def _pad_pair_judged(a, b, pick):
    """OFFCHK3 (u-r855): pad-to-pad clearance between two components is on; within one component it follows the
    picked Clearance rule (IGNOREPADTOPADCLEARANCEINFOOTPRINT FALSE: judged); without a rules file it is skipped."""
    ca, cb = a["o"]["component"], b["o"]["component"]
    if ca != cb:
        return True
    r = pick("Clearance", a, b) if pick else None
    return bool(r) and r.values.get("IGNOREPADTOPADCLEARANCEINFOOTPRINT", "FALSE").upper() != "TRUE"


def _plane_reach(it, stack, plane_layers):
    """OFFCHK3: the plane layers a via (its start..stop span in the context stack) or a through-hole pad reaches."""
    if it["kind"] == "via":
        span = it.get("span")
        if span and span[0] in stack and span[1] in stack:
            i, j = sorted((stack.index(span[0]), stack.index(span[1])))
            return frozenset(stack[i:j + 1]) & plane_layers
        return plane_layers  # span not in the stack: a through via
    if it["kind"] == "pad" and it.get("layer") == "Multi-Layer" and not it.get("part_of"):
        return plane_layers
    return frozenset()


def _span(layers, start, stop):
    if start in layers and stop in layers:
        i, j = sorted((layers.index(start), layers.index(stop)))
        return frozenset(layers[i:j + 1])
    return frozenset(layers)


def _layers_of(item, layers):
    if "layers" in item:
        return item["layers"]
    own = frozenset(layers) if item["layer"] == "Multi-Layer" else frozenset((item["layer"],))
    return own - item["except"] if "except" in item else own


def _bbox(item):
    r = item["r"]; l, b, rr, t = _core_box(item["core"])
    return (l - r, b - r, rr + r, t + r)


def _near_pairs(items, reach):
    """Index pairs whose bounding boxes come within reach (sweep over x)."""
    boxes = [_bbox(i) for i in items]
    order = sorted(range(len(items)), key=lambda k: boxes[k][0])
    for n, i in enumerate(order):
        for j in order[n + 1:]:
            if boxes[j][0] > boxes[i][2] + reach:
                break
            if boxes[j][1] <= boxes[i][3] + reach and boxes[i][1] <= boxes[j][3] + reach:
                yield (i, j) if i < j else (j, i)


# ---------------------------------------------------------------- checks
def _row(cls, nets, objects, at, measured, required, **extra):
    row = {"class": cls, "nets": sorted(set(n for n in nets if n)), "objects": list(objects),
           "at_mm": [round(at[0] / NM, 4), round(at[1] / NM, 4)] if at else None,
           "measured_mm": None if measured is None else round(measured / NM, 4),
           "required_mm": None if required is None else round(required / NM, 4)}
    row.update(extra)
    return row


def _merge_samples(rows):
    """One row per (class, rule, nets, objects, ...): an arc is checked as many chords under one label, so a pair
    near an arc gave one row per chord. The merged row keeps the worst (smallest) measured gap and its location and
    gets `samples` (the merged row count) when more than one row merged."""
    groups: dict[str, list[dict[str, Any]]] = {}
    for r in rows:
        key = json.dumps({k: v for k, v in r.items() if k not in ("at_mm", "measured_mm")}, sort_keys=True,
                         default=str)
        groups.setdefault(key, []).append(r)
    out = []
    for g in groups.values():
        worst = min(g, key=lambda r: math.inf if r["measured_mm"] is None else r["measured_mm"])
        out.append(worst if len(g) == 1 else dict(worst, samples=len(g)))
    return out


def _vias_per_pad(rows):
    """DRCKINDS2 (c): native DRC gives ONE ViasUnderSMD row per pad (V2: U1.49 = 1 row, not 1 per via). Rows of the
    same pad (and rule, blocking) merge into one: objects = [worst via, pad], the worst (smallest) gap and its
    location, and `vias` = every via label under the pad (sorted) when more than one via is under it."""
    groups: dict[str, list[dict[str, Any]]] = {}
    out: list[Any] = []
    for r in rows:
        if r["class"] != "ViasUnderSMD":
            out.append(r); continue
        key = json.dumps([r["objects"][1], r.get("rule"), r.get("blocking", True)], default=str)
        if key not in groups:
            groups[key] = []; out.append(key)
        groups[key].append(r)
    merged = []
    for r in out:
        if not isinstance(r, str):
            merged.append(r); continue
        g = groups[r]
        worst = min(g, key=lambda x: math.inf if x["measured_mm"] is None else x["measured_mm"])
        vias = sorted({x["objects"][0] for x in g})
        merged.append(worst if len(vias) == 1 and len(g) == 1 else dict(worst, vias=vias))
    return merged


def check(copper: list[Any], context: list[Any] = (), *, clearance: int | None = None, hole_gap: int | None = None,
          mask_sliver: int | None = None, mask_expansion: int | None = None, via_mask_expansion: int | None = None,
          tented: bool | None = None, plane_net: Iterable[str] = (), pair: Iterable[str] = (),
          pair_gap: int | None = None, pair_max_uncoupled: int | None = None, pad_pairs: bool = False,
          net: Iterable[str] = (), via_in_pad_ok: Iterable[str] = (), pair_end: Iterable[str] = (),
          pair_total: bool = False, rule_set: "drc_rules.RuleSet | None" = None) -> dict[str, Any]:
    """All rows (unsorted classes in CLASSES order); lengths in nm, the reply in mm. With a rule_set (the board's
    exported rules) Clearance, ViasUnderSMD, HoleToHoleClearance, MinimumSolderMaskSliver and UnRoutedNet are judged
    by the highest-priority matching rule (no matching rule: no row; each row names its rule)."""
    ctx = _context(list(context))
    layers = ctx["layers"] or ["Top Layer", "Bottom Layer"]
    nets = set(net) or None
    by_net = _copper(list(copper), nets, ctx["origin"])
    grid = _pull_grid(list(copper))
    bare = sorted({p["net"] for p in ctx["pads"].values() if p["net"] and p["net"] not in by_net
                   and (nets is None or p["net"] in nets)})  # nets without copper: unrouted from context pads
    if not by_net and not bare:
        raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", "no copper resources to check (empty input or --net "
                               "matched nothing)")
    mask = ctx["mask"]
    rules = {"clearance_default_nm": clearance or ctx["default_gap"] or DEFAULTS_NM["clearance"],
             "hole_gap_nm": hole_gap or DEFAULTS_NM["hole_gap"],
             "mask_sliver_nm": mask_sliver or (_mm(mask["sliver"]) if "sliver" in mask else DEFAULTS_NM["mask_sliver"]),
             "mask_expansion_nm": DEFAULTS_NM["mask_expansion"] if mask_expansion is None else mask_expansion}
    rules["via_mask_expansion_nm"] = (via_mask_expansion if via_mask_expansion is not None else
                                      _mm(mask["via_expansion"]) if "via_expansion" in mask else rules["mask_expansion_nm"])
    if mask_expansion is None and "via_expansion" in mask:
        rules["mask_expansion_nm"] = _mm(mask["via_expansion"])  # the via-sites reply reads one expansion for both
    # SITE-1A14: an expansion neither given nor read from the context is an assumption (the default), not a fact
    rules["mask_expansion_assumed"] = mask_expansion is None and "via_expansion" not in mask
    rules["via_mask_expansion_assumed"] = via_mask_expansion is None and "via_expansion" not in mask
    if rule_set is not None:  # the widest limit of each kind (search reach, rules_mm)
        rules.update(clearance_default_nm=rule_set.max_nm("Clearance", "GAP"),
                     hole_gap_nm=rule_set.max_nm("HoleToHoleClearance", "GAP"),
                     mask_sliver_nm=rule_set.max_nm("MinimumSolderMaskSliver", "MINSOLDERMASKWIDTH"))
    tented = bool(mask.get("tented")) if tented is None else tented
    plane_net = list(plane_net)  # PLANEAUTO1: --plane-net overrides; else plane nets come from the board data
    # SPLITPLANE1: a plane layer with split regions joins per region (its net, its outline), not by its whole-layer net
    splits = {L: rs for L, rs in ctx["splits"].items() if L in ctx["plane_layers"]}
    ctx["plane_nets"] = {n: Ls - set(splits) for n, Ls in ctx["plane_nets"].items() if Ls - set(splits)}
    split_nets: dict[str, set[str]] = {}
    for L, rs in splits.items():
        for net, _ring, _area in rs:
            if net:
                split_nets.setdefault(net, set()).add(L)
    derived = {} if plane_net else {n: sorted(ctx["plane_nets"].get(n, set()) | ctx["pour_layers"].get(n, set())
                                              | split_nets.get(n, set()))
                                    for n in sorted(set(ctx["plane_nets"]) | set(ctx["pour_layers"]) | set(split_nets))}
    planes = set(plane_net) | ctx["planes"] | set(derived)
    plane_sources = {n: "--plane-net" for n in plane_net}
    plane_sources.update({n: "context planes" for n in ctx["planes"] if n not in plane_sources})
    for n in derived:
        plane_sources.setdefault(n, ", ".join(
            [f"plane layer {L}" for L in sorted(ctx["plane_nets"].get(n, ()))]
            + [f"split {L}" for L in sorted(split_nets.get(n, ()))]
            + [f"pour {L}" for L in sorted(ctx["pour_layers"].get(n, ()))]))
    pad_ok = set(via_in_pad_ok)
    ends = _pair_ends(pair_end)
    gap_of = lambda n: ctx["gaps"].get(n, rules["clearance_default_nm"]) if clearance is None else clearance

    member = {}  # CLSCTX1: net -> the net classes it belongs to (rule_set.net_classes; InNetClass scopes)
    for cls, nets in (rule_set.net_classes if rule_set is not None else {}).items():
        for n in nets:
            member.setdefault(n, []).append(cls)
    classes_of = lambda n: sorted(member.get(n, ()))
    items = _items(by_net, layers)
    pads = list(ctx["pads"].values())
    for it in items + pads:
        it["L"] = _layers_of(it, layers)
        it["o"] = {"net": it["net"], "kind": it["kind"], "layers": it["L"], "in_polygon": it.get("in_polygon", False),
                   "component": it["label"].split(".")[0] if it["kind"] == "pad" else None,
                   "net_classes": classes_of(it["net"])}
        if it["kind"] in ("via", "pad"):  # InRegion of a point-region kind (PlaneConnect) judges the centre
            it["o"]["at"] = tuple(round(c) for c in _centre(it))
    undecided = []  # PRIOOPEN1: pairs a higher-priority unresolved rule may judge instead (native decides)
    pick = (lambda kind, a, b=None: rule_set.pick(kind, a["o"], None if b is None else b["o"])) if rule_set else None
    allx = items + pads
    plane_layers = frozenset(ctx["plane_layers"])
    groups: dict[tuple[str, str], list[int]] = {}  # POURJOIN1B: island id per poured piece, per (net, layer)
    for it in allx:  # OFFCHK3: the plane layers a drilled object reaches (None: no plane layers named, assumed)
        it["plane_reach"] = _plane_reach(it, ctx["stack"], plane_layers) if plane_layers else None
        smd = it["kind"] == "pad" and it.get("smd") and not it.get("part_of")
        if it["net"] in derived and (it["kind"] == "via" or it.get("layer") == "Multi-Layer" or smd):
            # PLANEAUTO1: a derived plane net joins only its own plane layers (in reach) and its pours (on its layers)
            # CALFIX1: an SMD pad reaches no plane layer; an own-net pour on its layer covering it joins it (native P2D)
            own = frozenset(ctx["plane_nets"].get(it["net"], ()))
            reach = frozenset() if smd else (
                it["plane_reach"] if it["plane_reach"] is not None else frozenset(plane_layers)) & own
            pours = frozenset(it["L"]) & frozenset(ctx["pour_layers"].get(it["net"], ()))
            # POURJOIN1: a pour joins it only where a poured piece covers it (the pour's shapes); unknown shapes join (note)
            known = {L: ctx["pour_shapes"].get((it["net"], L)) for L in pours}
            ctx["pour_unknown"].update((it["net"], L) for L in pours if known[L] is None)
            # POURJOIN1B: per layer, the poured pieces that cover it ("?" = shapes unknown: one node per layer)
            it["pour_join"] = {L: {"?"} if known[L] is None else {
                _island(groups, (it["net"], L), known[L], i) for i in _pour_pieces_core(known[L], it["core"], it["r"]
                                                                          + (TOUCH_NM if it["kind"] == "pad" else 0))}
                for L in pours}
            # SPLITPLANE1: on a split plane layer it reaches, it joins the region holding its centre if that region is
            # its net's (a pad of another net inside a split is not joined); PlaneConnect style decides later
            if not smd:
                raw = it["plane_reach"] if it["plane_reach"] is not None else frozenset(plane_layers)
                for L in sorted(raw & frozenset(splits)):
                    k = _split_at(splits[L], _centre(it))
                    if k is not None and splits[L][k][0] == it["net"]:
                        it["pour_join"][L] = {f"split{k}"}
            pours = frozenset(L for L, got in it["pour_join"].items() if got)
            it["plane_reach"] = reach | pours
        elif it["net"] in derived and it["kind"] in ("track", "arc"):
            # POURJOIN1B: an own-net track/arc touching a poured piece on its layer joins that piece (known shapes only)
            shapes = ctx["pour_shapes"].get((it["net"], it.get("layer")))
            if shapes:
                got = _pour_pieces(shapes, it["core"][1], it["core"][2], it["r"])
                if got:
                    it["pour_join"] = {it["layer"]: {_island(groups, (it["net"], it["layer"]), shapes, i) for i in got}}
    mask_src = _mask_rules(allx, rule_set, pad_flag=mask_expansion is not None,
                           via_flag=via_mask_expansion is not None)
    rows: list[dict[str, Any]] = []
    reach = max([gap_of(n) for n in {i["net"] for i in allx}] + [rules["hole_gap_nm"],
                rules["mask_sliver_nm"] + 2 * max([rules["mask_expansion_nm"], rules["via_mask_expansion_nm"]]
                                                  + [x["mask_rule"][0] for x in allx if "mask_rule" in x])])
    edges: dict[str, list[tuple[int, int]]] = {}
    at_index = {(x["label"], x.get("part_of")): k for k, x in enumerate(allx) if x["kind"] == "pad"}
    for k, x in enumerate(allx):  # OFFCHK2A: a pad's per-layer item is the same pad (one copper object through the hole)
        if x.get("part_of") and x["net"] and (x["part_of"], None) in at_index:
            edges.setdefault(x["net"], []).append((at_index[(x["part_of"], None)], k))
    n_pairs = 0
    boxed: set[str] = set()
    sliver_boxed = 0
    for i, j in _near_pairs(allx, reach):
        a, b = allx[i], allx[j]
        both_pads = a["kind"] == "pad" and b["kind"] == "pad"
        shared = a["L"] & b["L"]
        gap = at = None
        judged = not both_pads or pad_pairs or a["net"] == b["net"] or _pad_pair_judged(a, b, pick)
        if a.get("nocopper") or b.get("nocopper"):  # CTXFIX1 R1: a bare unplated hole is no copper object
            shared = frozenset()
        if shared and judged:
            gap, at = _gap(a, b); n_pairs += 1
        elif shared and ((a["net"] and b["net"]) or _np_pad(a, b) or _np_pad(b, a)):  # measured for shorts only
            gap, at = _gap(a, b)
        short = gap is not None and _units(gap, grid) <= 0 and (
            (a["net"] and b["net"] and a["net"] != b["net"]) or _np_pad(a, b) or _np_pad(b, a))
        if short and (a.get("boxed") or b.get("boxed")):
            # OFFCHK1-M1: an obstacle box is not the copper (a Multi-Layer box spans every layer's pad and can be far
            # larger: X1.5 shield pad 0.9x2.0 mm, box 2.1x3.2 mm): no ShortCircuit from it, like Clearance (note)
            boxed.update(x["label"] for x in (a, b) if x.get("boxed")); short = False
        if short:
            r = pick("ShortCircuit", a, b) if pick else None
            if pick is None or (r and r.values.get("ALLOWED", "FALSE").upper() != "TRUE"):
                # MIXGAPS1B: an overlap under one pull step may be a real gap below the pull's resolution
                limited = {"grid_limited": True, "grid_nm": grid} if grid > IU_NM and gap > -grid else {}
                rows.append(_row("ShortCircuit", [a["net"], b["net"]], [a["label"], b["label"]], at, gap, 0,
                                 **limited, **_named(r)))
        if gap is not None and judged:
            if a["net"] == b["net"] and a["net"]:
                if gap <= TOUCH_NM:
                    edges.setdefault(a["net"], []).append((i, j))
                via, pad = (a, b) if a["kind"] == "via" else (b, a)
                # DRCKINDS2 (b): a via touching the pad (gap 0) is a native row too (V2 S1.1#1/#2, CALIB17B gap <= 0)
                if via["kind"] == "via" and pad["kind"] == "pad" and pad["smd"] and gap <= 0:
                    r = pick("ViasUnderSMD", via, pad) if pick else None
                    if pick is None or (r and r.values.get("ALLOWED", "FALSE").upper() != "TRUE"):
                        # an exact touch (gap 0 to the nm) is a tie the offline data cannot break: native judges it
                        # in its own coordinate units (V2: S1.1#1/#2 flagged, Y1.4 the same touch not): `touching`
                        # + `grid_limited` (DRCKINDS2B, ruled like MIXGAPS borderline shorts: kept, blocking as usual)
                        tie = {"touching": True, "grid_limited": True} if abs(gap) < 1 else {}
                        rows.append(_row("ViasUnderSMD", [a["net"]], [via["label"], pad["label"]], at, gap, 0,
                                         blocking=pad["label"] not in pad_ok, **tie, **_named(r)))
            elif a.get("boxed") or b.get("boxed"):
                boxed.update(x["label"] for x in (a, b) if x.get("boxed"))
            else:
                r, blocker = rule_set.pick_open("Clearance", a["o"], b["o"]) if pick else (None, None)
                if blocker is not None:  # PRIOOPEN1: not silenced, not a violation: undecided when either rule flags it
                    need = r.nm("GAP") if r and "GAP" in r.values else None
                    other = _gap_of_rule(blocker)
                    if (need is not None and gap < need) or (other is not None and gap < other):
                        undecided.append(_row("Clearance", [a["net"], b["net"]], [a["label"], b["label"]], at, gap,
                                              need, **_named(r), unresolved_rule=blocker.name,
                                              unresolved_required_mm=None if other is None else round(other / NM, 4),
                                              unresolved_reason=blocker.reason))
                    r = None
                need = max(gap_of(a["net"]), gap_of(b["net"])) if pick is None else \
                    r.nm("GAP") if r and "GAP" in r.values else None
                if need is not None and _iu(gap) < _iu(need):
                    rows.append(_row("Clearance", [a["net"], b["net"]], [a["label"], b["label"]], at, gap, need,
                                     **_named(r)))
        ha, hb = _hole(a), _hole(b)
        if ha and hb:  # via/via, via/pad and pad/pad holes (PADHOLE-H2H)
            hg, hat = _gap(ha, hb)
            if a["kind"] == "via" and b["kind"] == "via":
                (ax, ay), (bx, by) = a["core"][1], b["core"][1]
            else:
                (ax, ay), (bx, by) = hat, hat
            r = pick("HoleToHoleClearance", a, b) if pick else None
            need = rules["hole_gap_nm"] if pick is None else r.nm("GAP") if r and "GAP" in r.values else None
            if need is not None and hg < need:
                rows.append(_row("HoleToHoleClearance", [a["net"], b["net"]], [a["label"], b["label"]],
                                 ((ax + bx) / 2, (ay + by) / 2), hg, need, **_named(r)))
        if ("via" in (a["kind"], b["kind"]) or both_pads) and (a.get("boxed") or b.get("boxed")):
            # OFFCHK2A: a bounding box is not the pad's mask opening either: no sliver row from it (coverage.boxed)
            boxed.update(x["label"] for x in (a, b) if x.get("boxed")); sliver_boxed += 1
        elif "via" in (a["kind"], b["kind"]) or both_pads:  # native checks pad/pad mask slivers too
            r = pick("MinimumSolderMaskSliver", a, b) if pick else None
            if pick is None:
                rows += _sliver(a, b, layers, rules, tented)
            elif r and "MINSOLDERMASKWIDTH" in r.values:
                rows += [dict(x, **_named(r)) for x in
                         _sliver(a, b, layers, dict(rules, mask_sliver_nm=r.nm("MINSOLDERMASKWIDTH")), tented)]
    undecided = _merge_samples(undecided)
    rows = _merge_samples(rows)  # arcs are checked as chords that share one label: one row per (rule, pair)
    rows = _vias_per_pad(rows)  # DRCKINDS2 (c): native gives one ViasUnderSMD row per pad
    plane_cov = _plane_connect(allx, rule_set, planes, plane_layers)
    if plane_cov is not None:
        plane_cov["plane_layers"] = sorted(plane_layers)
        if not plane_layers:
            plane_cov["summary"] += "; plane reach assumed (the context names no plane layers)"
    conn_info: dict[str, Any] = {}
    unrouted = _connectivity(by_net, allx, edges, planes, layers, conn_info) + _bare_nets(bare, allx, ctx["connections"])
    conn_info["endpoints"] = {o for r in unrouted if r["class"] == "UnRoutedNet" for o in r["objects"]}
    if rule_set is not None:  # UnRoutedNet rows only for nets a rule judges (DanglingVia: _dangle_severity)
        named = {}
        for n in {r["nets"][0] for r in unrouted if r["class"] == "UnRoutedNet" and r["nets"]}:
            named[n] = rule_set.pick("UnRoutedNet", {"net": n, "kind": "net", "net_classes": classes_of(n)})
        unrouted = [r if r["class"] != "UnRoutedNet" else dict(r, **_named(named.get((r["nets"] or [None])[0])))
                    for r in unrouted if r["class"] != "UnRoutedNet" or named.get((r["nets"] or [None])[0])]
    unrouted, dangle_cov = _dangle_severity(unrouted)
    rows += unrouted
    ant_cov = hs_cov = hs_note = None
    if rule_set is not None:
        rows += _widths(by_net, rule_set, layers, ctx.get("layer_ids") or {})
        rows += _via_necks(allx, rule_set, layers, ctx.get("layer_ids") or {})
        ant, ant_cov = _via_antennae(by_net, allx, edges, rule_set, planes, ctx, conn_info)
        rows += ant
        if rule_set.active("HoleSize"):  # HOLESIZE1B
            hs_rows, hs_open, hs_cov, hs_note = _hole_sizes(allx, rule_set)
            rows += hs_rows
            undecided += hs_open
    outline_active = rule_set is not None and bool(rule_set.active("BoardOutlineClearance"))
    if outline_active and ctx["outline"] is not None:
        got, open_rows = _outline_rows(allx, {k: v for k, v in ctx["pour_shapes"].items() if v}, ctx["outline"], rule_set,
                                       lambda net, layer: _pour_arc_dev(ctx, (net, layer)))
        rows += got
        undecided += open_rows
    elif outline_active:
        # no outline in the context: nothing was judged, so these rules stay native only (as a class missing from
        # the context does), not "checked"
        for r in rule_set.rules:
            if r.kind == "BoardOutlineClearance" and r.enabled and r.reason is None:
                rule_set._native(r, "no board_outline in the context")
    rows += _pairs(allx, edges, [tuple(p.split(",")) if isinstance(p, str) else tuple(p) for p in pair] + ctx["pairs"],
                   pair_gap if pair_gap is not None else rules["clearance_default_nm"], pair_max_uncoupled, ends,
                   pair_total)
    stale_cov = None
    if ctx["enabled"].get("Clearance") is not False:  # POURSTALE1: advisory, never a Clearance row
        stale, stale_cov = _stale_pours(ctx, allx, rule_set, gap_of, reach)
        rows += stale
    disabled = sorted(c for c, on in ctx["enabled"].items() if on is False and c in CLASSES)
    rows = [r for r in rows if r["class"] not in disabled]  # the native rule is off: no rows (context rule_enabled)
    stats = {"nets": len(by_net) + len(bare), "copper_items": len(items), "pads": sum(1 for p in pads if not p.get("part_of")),
             "pairs_measured": n_pairs}
    notes = list(ctx["notes"])
    if hs_note:
        notes.append(hs_note)
    if plane_cov is not None and plane_cov["source"] == "assumed":  # PLANERULE1: no rules file
        notes.append("plane connect rules unknown (no rules file): every via/TH pad of a plane net was joined to the "
                     "plane layers it reaches; pass --rules (the board's exported rules) to join only where a "
                     "PlaneConnect rule (Direct/Relief) covers it")
    if ctx["pour_unknown"]:  # POURJOIN1: no poured shapes read -> a via/TH pad spanning the pour layer is joined unverified
        notes.append("pour coverage unknown (no region shapes: older context, unread contour or hatched pour) for "
                     + ", ".join(f"{n} {L}" for n, L in sorted(ctx["pour_unknown"]))
                     + ": pour-net vias/TH pads on those layers were joined without a coverage test")
    holeless = sorted(p["label"] for p in pads if p["layer"] == "Multi-Layer" and "drill" not in p)
    if holeless:
        notes.append(f"HoleToHoleClearance: {len(holeless)} through-hole pads without hole_mm in the context (an older "
                     f"context or obstacle-only pads): pad holes not judged, vias only: {', '.join(holeless[:12])}"
                     + (f" (+{len(holeless) - 12} more)" if len(holeless) > 12 else ""))
    if boxed:
        names = sorted(boxed)
        notes.append(f"Clearance/ShortCircuit: {len(names)} pads known only as obstacle bounding boxes (not in the pads block; "
                     f"through-hole/NPTH or unknown shape) not judged: {', '.join(names[:12])}"
                     + (f" (+{len(names) - 12} more)" if len(names) > 12 else ""))
    coverage = rule_set.coverage() if rule_set is not None else \
        drc_rules.defaults_coverage(c for c in CLASSES if c not in RULE_ONLY)
    coverage["mask_expansion"] = _mask_coverage(mask_src, rules, rule_set is not None,
                                                (mask_expansion is not None, via_mask_expansion is not None))
    coverage["summary"] += "; " + coverage["mask_expansion"]["summary"]
    coverage["boxed"] = {"pads": len(boxed), "sliver_pairs_skipped": sliver_boxed}
    coverage["dangling_via"] = dangle_cov
    coverage["summary"] += "; " + dangle_cov["summary"]
    if stale_cov is not None and stale_cov["pours_judged"]:
        coverage["stale_pour"] = stale_cov
        coverage["summary"] += "; " + stale_cov["summary"]
    if ant_cov is not None:
        coverage["net_antennae"] = ant_cov
        coverage["summary"] += "; " + ant_cov["summary"]
    if plane_cov:
        coverage["plane_connect"] = plane_cov
        coverage["summary"] += "; " + plane_cov["summary"]
    if hs_cov is not None:
        coverage["hole_size"] = hs_cov
        coverage["summary"] += "; " + hs_cov["summary"]
    coverage["board_outline"] = _outline_coverage(ctx["outline"], outline_active, rule_set is not None)
    coverage["summary"] += "; " + coverage["board_outline"]["summary"]
    if ctx["truncated"]:  # OFFCHK2B T1: rows are missing, so no row count can say clean (report: ok False)
        coverage["truncated"] = ctx["truncated"]
        coverage["summary"] += ("; context truncated (" + ", ".join(sorted(ctx["truncated"])) + "): result incomplete, "
                                "never clean; read every page or narrow the context")
    return {"frame": ctx["frame"], "origin": ctx["origin"], "frame_assumed": ctx["frame_assumed"],
            "rules": rules, "tented": tented, "planes": sorted(planes), "plane_sources": plane_sources, "layers": layers, "stats": stats, "rows": rows,
            "undecided": undecided, "disabled": disabled, "coverage": coverage, "notes": notes,
            "pad_resolution_nm": ctx["pad_resolution_nm"]}


def _layer_key(layer, layers, ids=None):
    """Altium's per-layer prefix of a Width rule value, resolved like Altium by the native layer_id (DRC-3L): id 1 is
    TOPLAYER, id 32 BOTTOMLAYER, MIDLAYERn is id n+1, whatever the layer is named or where it sits in the stack (MiniPC:
    12_int11 = id 5 = MIDLAYER4). A context without layer_id (older pcb.routing.context): the first/last stack layer is
    TOPLAYER/BOTTOMLAYER (Altium's are always ids 1/32), a default name "Mid-Layer n" is MIDLAYERn, and only a
    user-named inner layer falls back to its stack position (a guess); None when unknown."""
    lid = (ids or {}).get(layer)
    if isinstance(lid, int):
        return "TOPLAYER" if lid == 1 else "BOTTOMLAYER" if lid == 32 else f"MIDLAYER{lid - 1}" if 2 <= lid <= 31 else None
    if layer in layers and layers.index(layer) in (0, len(layers) - 1):
        return "TOPLAYER" if layers.index(layer) == 0 else "BOTTOMLAYER"
    if layer in ("Top Layer", "Bottom Layer"):
        return "TOPLAYER" if layer == "Top Layer" else "BOTTOMLAYER"
    m = re.fullmatch(r"Mid-?Layer ?(\d+)", layer or "", re.I)
    if m:
        return f"MIDLAYER{int(m.group(1))}"
    return f"MIDLAYER{layers.index(layer)}" if layer in layers else None


def _widths(by_net, rule_set, layers=(), ids=None):
    """Width rows: each track/arc judged by the highest-priority Width rule whose scope matches it (InRegion: the
    box lies in the region or crosses its edge), like native DRC, against the value for its layer
    (<LAYER>_MINWIDTH/_MAXWIDTH) when the rule stores one, else MINLIMIT/MAXLIMIT."""
    rows = []
    for net, members in sorted(by_net.items()):
        for k, m in enumerate(members):
            kind = m.get("kind")
            if kind not in ("track", "arc"):
                continue
            w = m["width_nm"]
            if kind == "track":
                (x1, y1), (x2, y2) = m["start_nm"], m["end_nm"]; at = ((x1 + x2) / 2, (y1 + y2) / 2)
                pts = [(x1, y1), (x2, y2)]
            else:
                pts = _arc_points(m); at = pts[len(pts) // 2]
            xs, ys = [p[0] for p in pts], [p[1] for p in pts]
            box = (min(xs) - w / 2, min(ys) - w / 2, max(xs) + w / 2, max(ys) + w / 2)
            picked = rule_set.pick_width({"net": net, "kind": kind, "layers": frozenset((m["layer"],)),
                                          "component": None}, box)
            prefix = _layer_key(m["layer"], layers, ids)
            for r, (limit, summary, bad) in [(r, c) for r in picked or () for c in (
                    ("min", "MINLIMIT", lambda lim: w < lim - WIDTH_TOL_NM),
                    ("max", "MAXLIMIT", lambda lim: w > lim + WIDTH_TOL_NM))]:
                key = f"{prefix}_{limit.upper()}WIDTH" if prefix else summary
                key = key if key in r.values else summary
                if key in r.values and bad(r.nm(key)):
                    rows.append(_row("Width", [net], [f"{net}:{kind}#{k}"], at, w, r.nm(key), limit=limit, layer=m["layer"],
                                     **_named(r)))
    return rows


def _via_necks(allx, rule_set, layers=(), ids=None):
    """VIANECK1 (VIAROWS1 S/T/U/V live): a Width rule with CHECKCONNECTEDCOPPER=TRUE also judges the neck where an
    own-net track only touches a via from the side (its centreline stays outside the via): the contact chord
    2*sqrt(depth*(2r - depth)), depth = r + w/2 - dist, against the rule's min width (per-layer key, else MINLIMIT)
    picked for the track. Tangent (depth 0) = neck 0 = row; a gap = no row; a track ending in the via = no row, nor
    one sharing an end with a same-layer own-net track/arc that ends in the via (calib C1 NRST: arc#2 continues
    track#10 into the via, native silent). Native names the objects Net / Via ("Between Via on MultiLayer And Track on <layer>"); etch adds the track."""
    rows = []
    segs: dict[tuple[str, str], list[dict[str, Any]]] = {}
    for it in allx:
        if it["kind"] in ("track", "arc") and it["net"] and not it.get("in_polygon"):
            segs.setdefault((it["net"], it["label"]), []).append(it)
    by_net: dict[str, list[list[dict[str, Any]]]] = {}
    for (net, _), parts in sorted(segs.items()):
        by_net.setdefault(net, []).append(parts)
    for v in allx:
        if v["kind"] != "via" or not v["net"]:
            continue
        c, rv = v["core"][1], v["r"]
        ends = {parts[0]["label"]: (parts[0]["layer"], parts[0]["core"][1], parts[-1]["core"][2])
                for parts in by_net.get(v["net"], ())}
        joints = [(L, e) for L, a, b in ends.values() for e, o in ((a, b), (b, a))
                  if math.dist(c, o) <= rv + TOUCH_NM]  # far ends of tracks that end in the via
        for parts in by_net.get(v["net"], ()):
            t = parts[0]
            if t["layer"] not in v["L"]:
                continue
            L, a, b = ends[t["label"]]
            if any(J == L and min(math.dist(e, a), math.dist(e, b)) <= TOUCH_NM for J, e in joints):
                continue  # chained to a track ending in the via: joined through it, no neck
            d, q = min((_pt_seg(c, p["core"][1], p["core"][2]) for p in parts), key=lambda x: x[0])
            depth = rv + t["r"] - d
            if d <= rv or depth < -TOUCH_NM:  # centreline enters the via (an end or a pass) or a gap
                continue
            if min(math.dist(q, a), math.dist(q, b)) <= TOUCH_NM:
                # MIXGAPS1B (CALIB17B live, MixSig4L X: 7 rows, native 0): the track ENDS just outside the via (its end
                # cap overlaps it): no neck; VIAROWS1 S/T/U/V necks are mid-track side touches (nearest point inside)
                continue
            edge = max(d - t["r"], 0.0)
            neck = 2 * math.sqrt(max(rv * rv - edge * edge, 0.0)) if depth > 0 else 0.0
            pts = [p["core"][k] for p in parts for k in (1, 2)]
            xs, ys = [x for x, _ in pts], [y for _, y in pts]
            box = (min(xs) - t["r"], min(ys) - t["r"], max(xs) + t["r"], max(ys) + t["r"])
            picked = rule_set.pick_width({"net": v["net"], "kind": t["kind"], "layers": frozenset((t["layer"],)),
                                          "component": None}, box)
            for r in picked or ():
                if str(r.values.get("CHECKCONNECTEDCOPPER", "")).upper() != "TRUE":
                    continue
                prefix = _layer_key(t["layer"], layers, ids)
                key = f"{prefix}_MINWIDTH" if prefix and f"{prefix}_MINWIDTH" in r.values else "MINLIMIT"
                if key in r.values and neck < r.nm(key) - WIDTH_TOL_NM:
                    rows.append(_row("Width", [v["net"]], [v["label"], t["label"]], q, neck, r.nm(key), limit="min",
                                     layer=t["layer"], neck=True, **_named(r)))
    return rows


# VIAANT1B: which one-contact vias native leaves silent because the ratsnest already flags them (C2 GND
# via@36.600,15.760): "endpoint" = the via is an end of an offline UnRoutedNet row; "island" = the via lies in a
# non-main island of its net (shipped: VIAEND3B case b SWDIO_X via 36.95,10.25 is a ratsnest end in the main island
# and native flags it, so "endpoint" misses it). Coverage counts both.
VIA_ANT_UNROUTED = "island"


def _via_antennae(by_net, allx, edges, rule_set, planes, ctx=None, conn=None):
    """ANTVIA1 (VIAROWS1 S/T/U/V/K live): the NetAntennae rule picked for a via flags it when no own-net track/arc
    ENDS (centreline end) within the via radius + the rule's NETANTENNAETOLERANCE; a side contact, a tangent or no
    contact all flag, a track ending at the via (C1's 3 DanglingVias) does not. CALIB12 live: a pad (PA) or another
    via (PC) does not end an antenna (row); an own-net pour or plane under the via (PB) does (silent; C1 cannot tell
    pour from plane, so both stay silent and are listed unresolved). VIAANT1 (VIAEND1 case a live): an ended via with exactly one copper
    contact and no own-net pour/plane is still a row (contacts=1); 2+ contacts stay silent (DanglingVia advisory). A tolerance > 0 is counted (not live-proven).
    VIAANT1B (CALIB9A/MSTENDS1 C2 native silent): such a one-contact via is NOT a row when the ratsnest already flags
    it (VIA_ANT_UNROUTED: "endpoint" = an end of an UnRoutedNet row, "island" = in a non-main island of its net).
    -> (rows, coverage block)."""
    ends: dict[str, list[tuple[float, float]]] = {}
    for net, members in by_net.items():
        for m in members:
            if m.get("owner") == "polygon" or m.get("skipped") == "polygon_owned" or m.get("in_polygon") is True:
                continue
            if m.get("kind") == "track":
                ends.setdefault(net, []).extend([tuple(m["start_nm"]), tuple(m["end_nm"])])
            elif m.get("kind") == "arc":
                pts = _arc_points(m); ends.setdefault(net, []).extend([tuple(pts[0]), tuple(pts[-1])])
    nb: dict[int, set[int]] = {}
    for es in edges.values():
        for i, j in es:
            nb.setdefault(i, set()).add(j); nb.setdefault(j, set()).add(i)
    rows, silent, tol_vias, one_contact = [], [], 0, 0
    endpoints = (conn or {}).get("endpoints") or set()
    island_of = (conn or {}).get("island") or {}
    unrouted_by = {"endpoint": [], "island": []}
    for k, v in enumerate(allx):
        if v["kind"] != "via" or not v["net"]:
            continue
        r = rule_set.pick("NetAntennae", v["o"])
        if r is None:
            continue
        tol = r.nm("NETANTENNAETOLERANCE") if "NETANTENNAETOLERANCE" in r.values else 0
        c = v["core"][1]
        others = [allx[j] for j in nb.get(k, ()) if allx[j]["net"] == v["net"]]
        plane = v["net"] in planes and v.get("plane_style") not in ("NoConnect", "NoRule") \
            and v.get("plane_reach") != frozenset()
        poured = plane or any(o.get("in_polygon") or o["kind"] == "pour" for o in others)
        extra = {}
        if any(math.dist(c, e) <= v["r"] + tol + TOUCH_NM for e in ends.get(v["net"], ())):
            # VIAANT1 (VIAEND1 case a live): an ended via whose ONLY copper contact (track/arc/pad/via, any layer)
            # is that one object and that touches no own-net pour/plane is still a native NetAntennae (on the via)
            contacts = {o["label"] for o in others if not (o.get("in_polygon") or o["kind"] == "pour")}
            if poured or len(contacts) != 1:
                continue
            hit = {"endpoint": v["label"] in endpoints, "island": island_of.get(k, 0) > 0}
            for name, h in hit.items():
                if h:
                    unrouted_by[name].append(v["label"])
            if hit[VIA_ANT_UNROUTED]:
                continue
            one_contact += 1; extra = {"contacts": 1}
        elif poured:  # pour or plane ends it; a pad or via does not
            silent.append(v["label"]); continue
        tol_vias += tol > 0
        rows.append(_row("NetAntennae", [v["net"]], [v["label"]], c, None, tol, span=list(v["span"]), **extra,
                         **_named(r)))
    via_rows = len(rows)
    rows += _track_antennae(allx, nb, rule_set, ctx or {})
    cov = {"vias_flagged": via_rows, "vias_one_contact": one_contact,
           "one_contact_unrouted": {"variant": VIA_ANT_UNROUTED, **{n: len(x) for n, x in unrouted_by.items()},
                                    "vias": {n: sorted(x)[:12] for n, x in unrouted_by.items() if x}}, "tracks_flagged": len(rows) - via_rows, "pour_plane_silent": len(silent), "pour_plane_vias": sorted(silent)[:12],
           "unresolved": "pour vs plane (CALIB12 PB: a via under both cannot be told apart live)",
           "tolerance_unproven": tol_vias,
           "summary": f"NetAntennae: {via_rows} via rows (no own-net track/arc end inside; pads and vias do not end "
                      f"it; {one_contact} of them ended by their only copper contact); {len(silent)} vias ended by an own-net pour/plane (silent; pour vs plane unresolved); "
                      f"{len(rows) - via_rows} track/arc ends touching no own-net copper"
                      + (f"; {tol_vias} rows under a tolerance > 0 (not live-proven)" if tol_vias else "")}
    return rows, cov


def _track_antennae(allx, nb, rule_set, ctx):
    """MIXGAPS1B (CALIB17B live, MixSig4L X: +3V3 track from a via, far end free in the GND pour clearance): a
    track/arc END whose copper touches no own-net object (track, arc, via, pad, pour piece) is a NetAntennae row,
    even when its other end sits on a via. Searched among the item's touching neighbours (TOUCH_NM), so a rule
    tolerance > 0 is not applied to tracks (counted with the via rows' tolerance note). An own-net pour on the
    track's layer covering the end ends it (X: 3 GND ends native-silent). MIXGAPS1C (main ruling): only KNOWN pour
    geometry ends it; a pour whose shapes are unknown never hides a free end (no silent suppression)."""
    segs: dict[str, list[int]] = {}
    for k, it in enumerate(allx):
        if it["kind"] in ("track", "arc") and it["net"] and not it.get("in_polygon"):
            segs.setdefault(it["label"], []).append(k)
    rows = []
    for label, ks in segs.items():
        first = allx[ks[0]]
        r = rule_set.pick("NetAntennae", first["o"])
        if r is None:
            continue
        for k, end in ((ks[0], first["core"][1]), (ks[-1], allx[ks[-1]]["core"][2])):
            cap = ("seg", end, end)
            net, layer = first["net"], first.get("layer")
            if layer in (ctx.get("pour_layers") or {}).get(net, ()):
                shapes = (ctx.get("pour_shapes") or {}).get((net, layer))
                if shapes is not None and _pour_covers(shapes, end, allx[k]["r"]):
                    continue
            if not any(allx[j]["label"] != label and allx[j]["net"] == first["net"]
                       and _core_dist(cap, allx[j]["core"])[0] - allx[k]["r"] - allx[j]["r"] <= TOUCH_NM
                       for j in nb.get(k, ())):
                rows.append(_row("NetAntennae", [first["net"]], [label], end, None, 0, end="free", **_named(r)))
    return rows


def _gap_of_rule(rule):
    """The GAP (nm) of an unresolved rule, None when unreadable (an undecided pair then rests on the other rule)."""
    try:
        return rule.nm("GAP") if "GAP" in rule.values else None
    except (drc_rules.RulesError, ValueError):
        return None


def _outline_coverage(outline, active, with_rules):
    """OUTLINECTX1: what the BoardOutlineClearance class could judge; never silent when the outline is missing."""
    silk = "silk-to-outline native-only (advisory)"
    if not with_rules:
        state = "no rules file: not judged"
    elif not active:
        state = "no active BoardOutlineClearance rule"
    elif outline is None:
        state = "outline unavailable (no board_outline in the context): copper-to-outline not judged, native only"
    elif not outline["complete"]:
        state = "outline incomplete (" + ("; ".join(outline["notes"]) or "outer contour missing") + "): judged edges only"
    else:
        state = "checked"
    value = {"state": state, "silk": silk}
    if outline is not None:
        value.update(edges=len(outline["edges"]), cutouts=len({w for w, _r, _h in outline["rings"] if w != "board outline"}))
    value["summary"] = f"board outline: {state}; {silk}"
    return value


def _named(rule):
    return {"rule": rule.name} if rule is not None else {}


def _mask_rules(allx, rule_set, pad_flag, via_flag):
    """OFFCHK1B M2: each pad/via takes its mask expansion (and via tenting, ISTENTINGTOP/BOTTOM) from the
    highest-priority SolderMaskExpansion rule matching it, like native DRC; a --mask-expansion / --via-mask-expansion
    flag wins for its kind. Objects no rule judges keep the flag/context/default value. -> counts by source."""
    src = {"rule": 0, "flag": 0, "fallback": 0}
    for it in allx:
        if it["kind"] not in ("pad", "via"):
            continue
        if via_flag if it["kind"] == "via" else pad_flag:
            src["flag"] += 1; continue
        if rule_set is not None:
            r = rule_set.pick("SolderMaskExpansion", it["o"])
            if r is not None and "EXPANSION" in r.values:
                tent = tuple(r.values.get(k, "FALSE").upper() == "TRUE" for k in ("ISTENTINGTOP", "ISTENTINGBOTTOM"))
                it["mask_rule"] = (r.nm("EXPANSION"), tent, r.name)
                src["rule"] += 1; continue
        src["fallback"] += 1
    return src


def _mask_coverage(src, rules, with_rules, flags=(False, False)):
    """OFFCHK2B L1: each kind is labelled by where its value came from (flag, context, assumed default); flag-set
    objects are counted apart from objects no rule judges. M1: a pad/via's own mask mode (manual, none, from hole
    edge) is not in the copper/context rows: such objects are judged by the rule (per_object_mode: not read)."""
    def label(flag, assumed):
        return "flag" if flag else "assumed default" if assumed else "context"
    fb = (f"{label(flags[0], rules['mask_expansion_assumed'])} {rules['mask_expansion_nm'] / NM:g} mm (pads), "
          f"{label(flags[1], rules['via_mask_expansion_assumed'])} {rules['via_mask_expansion_nm'] / NM:g} mm (vias)")
    base = {"objects_rule": src["rule"], "objects_flag": src["flag"], "objects_fallback": src["fallback"],
            "per_object_mode": "not read"}
    if with_rules and not src["fallback"] and not src["flag"]:
        return dict(base, source="rule",
                    summary=f"mask expansion from SolderMaskExpansion rules ({src['rule']} pads/vias)")
    why = [] if with_rules else ["no rules file"]
    if with_rules and src["fallback"]:
        why.append(f"{src['fallback']} pads/vias without a judging SolderMaskExpansion rule")
    if src["flag"]:
        why.append(f"{src['flag']} pads/vias set by flag")
    return dict(base, source="mixed" if src["rule"] else "fallback", summary=f"mask expansion {fb} ({'; '.join(why)})"
                + (f"; {src['rule']} pads/vias from SolderMaskExpansion rules" if src["rule"] else ""))


def _plane_connect(allx, rule_set, planes, plane_layers=frozenset()):
    """OFFCHK2B M3 + PLANERULE1 (native CALIB7/CALIB8): each via/through-hole pad of a plane net takes its PlaneConnect
    rule (highest priority, scope subset + InRegion at its centre) from the board's exported rules. It joins a plane
    layer ONLY under a rule with style Direct/Relief, whatever the PlaneClearance (native C2 copy: joined at an edge
    gap of 0.1906 mm < 0.2 mm); NoConnect or NO matching rule leaves it off every plane layer (native: UnRoutedNet).
    Its pour joins stay (PolygonConnect). Relief values are read and reported, not judged; dead copper or islands
    from relief rings are not modelled. No rules file: every drilled item joins (rules unknown, said in a note)."""
    drilled = [it for it in allx if it["net"] in planes and (it["kind"] == "via" or it.get("layer") == "Multi-Layer")
               and not it.get("part_of")]
    if not drilled:
        return None
    if rule_set is None:
        return {"source": "assumed", "objects": len(drilled), "summary": f"plane connect rules unknown (no rules "
                f"file): {len(drilled)} drilled objects of plane nets joined, assumed"}
    styles: dict[str, int] = {}; used: dict[str, dict[str, Any]] = {}; unruled: list[str] = []
    for it in drilled:
        r = rule_set.pick("PlaneConnect", it["o"])
        if r is None:  # PLANERULE1: no PlaneConnect rule = no plane join (its pour joins stay)
            unruled.append(it["label"])
            _off_splits(it, plane_layers)
            if it.get("plane_reach") is None:  # no plane layers named: off every plane
                it["plane_style"] = "NoRule"
            else:
                it["plane_reach"] = it["plane_reach"] - plane_layers
            continue
        style = r.values.get("PLANECONNECTSTYLE", "Relief")
        it["plane_style"] = style; styles[style] = styles.get(style, 0) + 1
        if style == "NoConnect":
            _off_splits(it, plane_layers)
        mm = lambda k: round(r.nm(k) / NM, 4) if k in r.values else None
        used[r.name] = {"style": style, "conductor_width_mm": mm("RELIEFCONDUCTORWIDTH"),
                        "air_gap_mm": mm("RELIEFAIRGAP"), "expansion_mm": mm("RELIEFEXPANSION"),
                        "entries": int(r.values["RELIEFENTRIES"]) if r.values.get("RELIEFENTRIES") else None}
    nc = styles.get("NoConnect", 0); n = len(unruled)
    return {"source": "rule" if not n else "mixed" if styles else "none", "objects_rule": len(drilled) - n,
            "objects_unruled": n, "unruled": sorted(unruled)[:12], "no_connect": nc, "styles": styles, "rules": used,
            "summary": f"plane connect from PlaneConnect rules ({len(drilled) - n} drilled objects"
            + (f", {nc} NoConnect" if nc else "")
            + (f"; {n} with no PlaneConnect rule: not joined to a plane" if n else "") + ")"}


def _sliver(a, b, layers, rules, tented):
    out = []
    if a["kind"] not in ("via", "pad") or b["kind"] not in ("via", "pad"):
        return out  # tracks open no mask
    for side, layer in ((0, layers[0]), (1, layers[-1])):
        opened, least = [], []
        for it in (a, b):
            if layer not in it["L"]:
                break
            key = "via_mask_expansion" if it["kind"] == "via" else "mask_expansion"
            ruled = it.get("mask_rule")  # (expansion nm, (tent top, tent bottom), rule name) from the board's rule
            if it["kind"] == "via" and (tented or it["tent"][side] or (ruled and ruled[1][side])):
                break
            if ruled:
                opened.append(ruled[0]); least.append(ruled[0])
                continue
            opened.append(rules[key + "_nm"])
            least.append(0 if rules.get(key + "_assumed") else rules[key + "_nm"])
        if len(opened) < 2:
            continue
        gap, at = _gap(a, b)
        g = gap - sum(opened)
        if not 0 < g < rules["mask_sliver_nm"]:
            # SITE-1A14: an assumed expansion may merge openings that the board's real (smaller, down to 0) expansion
            # keeps apart (native 0.173 mm web, offline merged): judge the web at the least expansion too
            g = gap - sum(least)
        if 0 < g < rules["mask_sliver_nm"]:
            pad = next((x for x in (a, b) if x["kind"] == "pad"), None)
            blocking = pad is not None and any(x["kind"] == "via" and x["net"] != pad["net"] for x in (a, b))  # H177
            out.append(_row("MinimumSolderMaskSliver", [a["net"], b["net"]], [a["label"], b["label"]], at, g,
                            rules["mask_sliver_nm"], layer=layer, blocking=blocking))
    if len(out) == 2 and a["kind"] == "via" and b["kind"] == "via":
        # MIXGAPS1B (CALIB17B live, MixSig4L X: 9 via-via pairs): native names a via-via sliver ONCE per pair,
        # "MultiLayer vs MultiLayer", not once per mask side; the smaller web is kept (pads stay per side, unproven)
        out = [dict(min(out, key=lambda row: row["measured_mm"]), layer="Multi-Layer")]
    return out


def _off_splits(it, plane_layers):
    """SPLITPLANE1: a NoConnect / unruled drilled object joins no split region (its pour joins stay)."""
    if it.get("pour_join"):
        it["pour_join"] = {L: g for L, g in it["pour_join"].items() if L not in plane_layers}


def _join_nodes(it):
    """POURJOIN1B: the plane/pour nodes an object joins: ("pour", layer, piece) per covering piece ("?" unknown
    shapes), ("plane", layer) per other reached layer of a derived net, ("plane", "*") when reach is not per layer."""
    pj = it.get("pour_join")
    if pj is None:  # not a derived plane/pour net object: one common plane node (reach unknown or any plane layer)
        return [("plane", "*")] if it.get("plane_reach") is None or it["plane_reach"] else []
    reach = it.get("plane_reach")
    nodes = [("pour", L, i) for L, got in sorted(pj.items()) for i in sorted(got, key=str)]
    if it["kind"] in ("track", "arc"):
        # POURISLAND1 (CALIB15 TWO/BR live): a track/arc reaches no plane layer; it joins only the pieces it touches
        # (with no plane layers named, "plane *" joined every own-net track to the whole net: islands missed)
        return nodes
    if reach is None:
        return nodes + [("plane", "*")]
    return nodes + [("plane", L) for L in sorted(reach) if L not in pj]


def _connectivity(by_net, allx, edges, planes, layers, info=None):
    """info (VIAANT1B): filled with "island": {allx index: island index} for nets of 2+ islands (0 = the main one)."""
    rows = []
    for net in sorted(by_net):
        idx = [k for k, it in enumerate(allx) if it["net"] == net]
        parent = {k: k for k in idx}

        def find(k):
            while parent[k] != k:
                parent[k] = parent[parent[k]]; k = parent[k]
            return k
        for i, j in edges.get(net, ()):
            parent[find(i)] = find(j)
        on_plane = set()
        if net in planes:
            drilled = [k for k in idx if (allx[k]["kind"] == "via" or allx[k].get("layer") == "Multi-Layer")
                       and allx[k].get("plane_style") not in ("NoConnect", "NoRule")  # M3 + PLANERULE1: off the plane
                       and allx[k].get("plane_reach") != frozenset()
                       or allx[k]["kind"] == "pad" and allx[k].get("smd") and not allx[k].get("part_of")
                       and allx[k].get("plane_reach")]  # CALFIX1: an SMD pad its own-net pour covers
            on_plane = set(drilled)  # OFFCHK3: only objects whose span reaches a plane layer (none named: all)
            # POURJOIN1B: objects join through a shared node: one plane layer, or one poured piece on one layer
            # (separate pieces and other layers only through a via/TH pad reaching both); no plane layers named or
            # a non-derived plane net (--plane-net, context planes): one common plane node as before
            owner: dict[Any, int] = {}
            for k in drilled + [k for k in idx if k not in on_plane and allx[k].get("pour_join")]:
                for node in _join_nodes(allx[k]):
                    if node in owner:
                        parent[find(k)] = find(owner[node])
                    else:
                        owner[node] = k
        groups: dict[int, list[int]] = {}
        for k in idx:
            groups.setdefault(find(k), []).append(k)
        islands = sorted(groups.values(), key=lambda g: (-len(g), min(g)))
        if len(islands) > 1:  # MSTROWS1: one row per ratsnest (MST) edge; POURJOIN1: island = the isolated group
            if info is not None:
                info.setdefault("island", {}).update({k: gi for gi, g in enumerate(islands) for k in g})
            rows += _mst_rows(net, [[allx[k] for k in sorted(g)] for g in islands])
        reach_known = any(allx[k].get("plane_reach") is not None for k in idx)
        if net not in planes or reach_known:  # OFFCHK3: a plane net's via off every plane layer can dangle
            for k in idx:
                it = allx[k]
                if it["kind"] != "via" or k in on_plane:
                    continue
                touched, ends = set(), set()
                for i, j in edges.get(net, ()):
                    if k in (i, j):
                        touched |= allx[j if i == k else i]["L"]
                        if allx[j if i == k else i]["kind"] in ("track", "arc"):
                            ends.add(j if i == k else i)
                # VIAEND3B (live LED_R/USB_D_P, native silent): a branch point of 3+ own-net tracks/arcs is no dangling
                # via, even on one layer; 2 ends on one layer stay advisory (OFFCHK3C _ended_nets)
                if len(touched & it["L"]) < 2 and len(ends) < 3:
                    rows.append(_row("DanglingVia", [net], [it["label"]], it["core"][1], None, None,
                                     layers_touched=len(touched & it["L"])))
    return rows


def _dangle_severity(rows):
    """OFFCHK3C (ruling 02:09): DanglingVia (a via on fewer than two layers) is an etch-only check with no native
    equivalent (live: 0 on C1/C3/C4 where offline finds 3; their track ends sit in the via, so NetAntennae (ANTVIA1)
    stays silent too). A DanglingVia row is
    therefore always advisory (blocking False, never ok=False), whatever rules the board has.
    -> (rows, coverage block saying so)."""
    n = 0
    out = []
    for r in rows:
        if r["class"] == "DanglingVia":
            r = dict(r, blocking=False, etch_only=True)
            n += 1
        out.append(r)
    cov = {"native_rule": None, "etch_only": True, "blocking": 0, "advisory": n,
           "summary": f"DanglingVia = etch-only advisory check (no native twin; via antennae: NetAntennae): "
                      f"{n} advisory"}
    return out, cov


STALE_TOL_NM = 254  # POURSTALE1: 0.01 mil below the rule (vertices carry 0.1 um; CALIB16 stale pour: 1 um short)


POUR_ARC_DEV_NM = 12_700  # POURSTALE1C: Altium's default polygon Arc Approximation (0.5 mil): host pour arcs deviate up to this
# POURSTALE1D: FALLBACK only: a pours row's own arc_approximation_nm is used when the context lists it (_pour_arc_dev)


def _pour_arc_dev(ctx, key):
    """POURSTALE1D: (deviation nm, source) for a pour (net, layer): the pour's own Arc Approximation when every pours
    row of that key lists arc_approximation_nm (several pours: the largest), else the fallback POUR_ARC_DEV_NM =
    12.7 um (Altium's default Arc Approximation, 0.5 mil; the host context table has no such column yet)."""
    devs = ctx.get("pour_arc_dev", {}).get(key) or []
    if devs and all(d is not None for d in devs):
        return max(devs), "pour arc_approximation_nm (context)"
    return POUR_ARC_DEV_NM, "default 12.7 um (Altium Arc Approximation 0.5 mil; not in context)"


def _arc_ring_gap(arc, ring, r, dev=POUR_ARC_DEV_NM):
    """POURSTALE1C: gap (nm) from a copper arc (true arc: centre, radius, sweep; half-width r) to a pour ring. The pour
    outline around an arc is a concentric circle; the host lists it as a polygon that over-covers the true outline:
    on the arc's centre side (the pour boundary bulges toward the arc) as TANGENT edges whose vertices stick out
    (CALIB10 H SWCLK arc#6: edges 150.000 um from the centre, vertices 150.68-150.78 um, native 5.906 mil = 0.15001
    mm), elsewhere as chords with vertices on the outline. A centre-side vertex next to an edge whose foot (closest
    point to the centre) lies in the sweep, standing at most `dev` (the pour's Arc Approximation, POURSTALE1D; fallback
    POUR_ARC_DEV_NM = 12.7 um) beyond that foot, is measured at the
    foot (the true outline); every other vertex as it is, to the true arc (not its chords)."""
    m, pts = arc
    cx, cy = m["center_nm"]; rad = m["radius_nm"]
    a0 = m["start_angle_udeg"] / 1e6
    sweep = (((m["end_angle_udeg"] - m["start_angle_udeg"]) % copper_ir.FULL_TURN_UDEG)
             or copper_ir.FULL_TURN_UDEG) / 1e6

    def in_sweep(q):
        return (math.degrees(math.atan2(q[1] - cy, q[0] - cx)) - a0) % 360 <= sweep

    feet = []  # per edge k (ring[k] -> ring[k + 1]): its foot radius when the foot lies in the sweep, else None
    for a, b in zip(ring, ring[1:] + ring[:1]):
        foot, f = _pt_seg((cx, cy), a, b)
        feet.append(foot if foot < rad and in_sweep(f) else None)
    best = None
    for k, q in enumerate(ring):
        rq = math.hypot(q[0] - cx, q[1] - cy)
        near = [x for x in (feet[k - 1], feet[k]) if x is not None]
        if near and rq < rad and rq - max(near) <= dev:
            g = rad - max(near) - r
        elif in_sweep(q):
            g = abs(rq - rad) - r
        else:
            g = min(math.hypot(q[0] - e[0], q[1] - e[1]) for e in (pts[0], pts[-1])) - r
        best = g if best is None else min(best, g)
    return best


def _core_ring_gap(core, ring, r, arc_gap=None):
    """POURSTALE1: gap (nm) from a copper object (core + radius r) to a pour ring, measured at the ring's VERTICES:
    the host lists poured arcs as chords whose vertices sit on the true outline (a chord cuts up to ~12 um into a
    via's clearance circle: CALIB9A NRST via 0.1377 < 0.15 mm by chords, native clean). A ring edge reaching into
    the object itself (chord distance <= 0: copper moved into the pour) is an overlap (gap from the chords)."""
    edges = list(zip(ring, ring[1:] + ring[:1]))
    segs = _core_edges(core)
    chord = min(_seg_seg(s, e, c, d)[0] for s, e in segs for c, d in edges) - r
    if chord <= 0:
        return chord
    if arc_gap is not None:  # POURSTALE1C: a copper arc is measured against its true arc
        return arc_gap()
    return min(_pt_seg(q, s, e)[0] for q in ring for s, e in segs) - r


def _core_points(core):
    if core[0] == "seg":
        return [core[1], core[2]]
    if core[0] == "poly":
        return list(core[1]) + [_core_centre(core)]
    l, b, r, t = core[1]
    return [(l, b), (r, t), ((l + r) / 2, (b + t) / 2)]


def _ring_box(ring):
    xs = [q[0] for q in ring]; ys = [q[1] for q in ring]
    return (min(xs), min(ys), max(xs), max(ys))


def _stale_pours(ctx, allx, rule_set, gap_of, reach):
    """POURSTALE1: ONE advisory StalePour row per pour (net + layer; the pours table names no pour) whose poured
    region pieces lie closer than the governing Clearance rule to other-net copper on that layer. Altium pours
    keep the rule when poured, so such a pour was poured under an older/looser rule or before the copper moved:
    native DRC lists Clearance rows with a "Poly on <layer>" primitive that vanish on repour (CALIB16 B: 146 -> 0).
    These are never Clearance rows and never block; the hint says repour. Pours of unknown shapes are not judged.
    -> (rows, coverage block)."""
    rows, rule_names, judged = [], set(), 0
    memo = {}  # POURSTALE1C: an arc's chord items share one true-arc measurement per ring

    def _ring_gap_of(it, ring, dev):
        if it.get("arc") is None:
            return _core_ring_gap(it["core"], ring, it["r"])
        key = (id(it["arc"][0]), id(ring))

        def arc_gap():
            if key not in memo:
                memo[key] = _arc_ring_gap(it["arc"], ring, it["r"], dev)
            return memo[key]
        return _core_ring_gap(it["core"], ring, it["r"], arc_gap)
    for (net, layer), shapes in sorted(ctx["pour_shapes"].items()):
        if not shapes:
            continue
        judged += 1
        pour = f"{net} pour on {layer}"
        dev, dev_src = _pour_arc_dev(ctx, (net, layer))
        po = {"net": net, "kind": "polygon", "layers": [layer], "in_polygon": True,
              "component": None, "net_classes": []}
        rings = [(ring, _ring_box(ring)) for outers, holes in shapes for ring in outers + holes]
        worst, near = None, set()
        for it in allx:
            if it["net"] == net or layer not in it["L"] or it.get("boxed") or it.get("nocopper"):
                continue
            bx = _bbox(it)
            ins = any(_inside_piece(p, piece) for p in _core_points(it["core"]) for piece in shapes)
            gaps = [] if ins else [_ring_gap_of(it, ring, dev) for ring, rb in rings
                                   if not (rb[0] > bx[2] + reach or rb[2] < bx[0] - reach
                                           or rb[1] > bx[3] + reach or rb[3] < bx[1] - reach)]
            if not ins and not gaps:
                continue
            gap = -it["r"] if ins else min(gaps)
            if rule_set is not None:
                r = rule_set.pick_open("Clearance", po, it["o"])[0]
                need = r.nm("GAP") if r is not None and "GAP" in r.values else None
            else:
                r, need = None, max(gap_of(net), gap_of(it["net"]))
            if need is None or gap >= need - STALE_TOL_NM:
                continue
            near.add(it["label"].split("#")[0] if it["kind"] == "arc" else it["label"])
            if worst is None or need - gap > worst[1] - worst[0]:
                worst = (gap, need, r, it)
        if worst is None:
            continue
        gap, need, r, it = worst
        if r is not None:
            rule_names.add(r.name)
        rows.append(_row("StalePour", [net], [pour, it["label"]], _centre(it), gap, need, **_named(r), pour=pour,
                         layer=layer, objects_near=len(near), blocking=False, native_twin="Clearance (Poly)",
                         arc_approx_nm=dev, arc_approx_source=dev_src))
    names = sorted(rule_names)
    cov = {"native_rule": "Clearance" + (f" ({', '.join(names)})" if names else ""), "blocking": 0,
           "advisory": len(rows), "pours_judged": judged,
           "summary": f"StalePour = advisory (pour closer than its Clearance rule"
                      + (f" {', '.join(names)}" if names else "") + f": repour): {len(rows)} of {judged} pours"}
    return rows, cov


def _bare_nets(nets, allx, connections):
    """UnRoutedNet for a net with pads but no copper: one row per context connection (the native ratsnest),
    else one per pad island beyond the first (pads that touch are one island)."""
    rows = []
    for net in nets:
        conns = [c for c in connections if c[0] == net]
        if conns:
            rows += [_row("UnRoutedNet", [net], [a, b], at, None, None, island_objects=1) for _, a, b, at in conns]
            continue
        pads = [it for it in allx if it["kind"] == "pad" and it["net"] == net]
        groups: list[list[dict[str, Any]]] = []
        for p in pads:
            hit = [g for g in groups if any(p["L"] & q["L"] and _gap(p, q)[0] <= TOUCH_NM for q in g)]
            merged = [p] + [q for g in hit for q in g]
            groups = [g for g in groups if g not in hit] + [merged]
        if len(groups) > 1:
            rows += _mst_rows(net, groups, island_list=False)
    return rows


def _anchors(it):
    """Ratsnest end points of an object: pad and via centres, both ends of a track or arc segment."""
    c = it["core"]
    if it["kind"] in ("track", "arc"):
        return [c[1], c[2]]
    return [_centre(it)]


_RANK = {"pad": 0, "via": 1}  # MSTROWS1: which object names a shared ratsnest end point


def _mst_rows(net, groups, island_list=True):
    """MSTROWS1: UnRoutedNet rows as Altium's ratsnest draws them: a Kruskal minimum spanning tree over the net's
    subnets (groups[0] = the main one), edge weight = the shortest distance between end points (_anchors) of two
    objects of the two subnets (native C2: U1-35 -> track 79 end, via -> via). One row per MST edge, oriented away from
    groups[0]: objects = [object on the main side, object of the subnet it joins]; island* = that subnet. Ties break
    on (distance rounded to 1 nm, group order, object order); at one point a pad names the end before a via, a via
    before a track (native C2: Pad U1-35, not the track ending on it): deterministic for one input. Offline approximation:
    native C2 links the same subnets but draws B-A and B-C via to via (MSTROWS1 Flag), not the nearest pair."""
    pts = [[(a, i, it) for i, it in enumerate(g) for a in _anchors(it)] for g in groups]
    edges = []
    for gi in range(len(groups)):
        for gj in range(gi + 1, len(groups)):
            best = None
            for a, ia, x in pts[gi]:
                for b, ib, y in pts[gj]:
                    key = (round(math.hypot(a[0] - b[0], a[1] - b[1])), _RANK.get(x["kind"], 2) + _RANK.get(y["kind"], 2),
                           ia, ib)
                    if best is None or key < best[0]:
                        best = (key, x, y, b, a)
            edges.append(((best[0][0], gi, gj, best[0][2], best[0][3]), best[1:]))
    edges.sort(key=lambda e: e[0])
    parent = list(range(len(groups)))

    def find(k):
        while parent[k] != k:
            parent[k] = parent[parent[k]]; k = parent[k]
        return k
    adj: dict[int, list] = {}
    for key, pair in edges:
        gi, gj = key[1], key[2]
        if find(gi) != find(gj):
            parent[find(gi)] = find(gj)
            adj.setdefault(gi, []).append((key, gj, pair[0], pair[1], pair[2]))
            adj.setdefault(gj, []).append((key, gi, pair[1], pair[0], pair[3]))
    rows, seen, todo = [], {0}, [0]
    while todo:
        g = todo.pop(0)
        for key, h, mine, theirs, at in sorted(adj.get(g, ()), key=lambda e: e[0]):
            if h in seen:
                continue
            seen.add(h); todo.append(h)
            extra = {"island_objects": len(groups[h]), "mst_mm": round(key[0] / NM, 4)}
            if island_list:
                extra["island"] = sorted({it["label"] for it in groups[h]})[:8]
            rows.append(_row("UnRoutedNet", [net], [mine["label"], theirs["label"]], at, None, None, **extra))
    return rows


def _centre(it):
    return _core_centre(it["core"])


def _pair_ends(specs):
    """NET=PAD_A,PAD_B -> {net: (pad_a, pad_b)}."""
    out = {}
    for spec in specs or ():
        net, _, pads = str(spec).partition("=")
        ab = [x.strip() for x in pads.split(",") if x.strip()]
        if not net.strip() or len(ab) != 2:
            raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", f"pair end {spec!r}: expected NET=PAD_A,PAD_B")
        out[net.strip()] = tuple(ab)
    return out


def _through(allx, edges, net, end):
    """Shortest copper path pad -> pad over the net's tracks/arcs (split at contacts), vias and pads join at no cost.
    Returns (length nm, [sub-segment items on the path]) or None when the ends are not joined."""
    idx = [k for k, it in enumerate(allx) if it["net"] == net]
    segs = [k for k in idx if allx[k]["kind"] in ("track", "arc")]
    cuts = {k: {0.0, math.dist(allx[k]["core"][1], allx[k]["core"][2])} for k in segs}
    links: list[tuple[Any, Any]] = []

    def t_on(k, p):
        a, b = allx[k]["core"][1], allx[k]["core"][2]; la = math.dist(a, b)
        if la == 0:
            return 0.0
        return min(la, max(0.0, ((p[0] - a[0]) * (b[0] - a[0]) + (p[1] - a[1]) * (b[1] - a[1])) / la))
    for i, j in edges.get(net, ()):
        for k, o in ((i, j), (j, i)):
            if k not in cuts:
                continue
            other = allx[o]
            if other["kind"] in ("track", "arc"):
                pts = (other["core"][1], other["core"][2])
                hit = [p for p in pts if _pt_seg(p, allx[k]["core"][1], allx[k]["core"][2])[0] <= allx[k]["r"] + TOUCH_NM]
                for p in hit:
                    t = round(t_on(k, p)); cuts[k].add(t)
                    links.append(((k, t), (o, round(t_on(o, p)))))
            else:  # signal.py rule: a pad/via joins the track's ends that lie in its copper, else the nearest point
                seg = allx[k]["core"]
                inside = [p for p in (seg[1], seg[2]) if _gap({"core": ("seg", p, p), "r": 0.0}, other)[0] <= TOUCH_NM]
                for p in inside or [_pt_seg(_centre(other), seg[1], seg[2])[1]]:
                    t = round(t_on(k, p)); cuts[k].add(t); links.append(((k, t), ("x", o)))
    graph: dict[Any, list[tuple[Any, float]]] = {}
    add = lambda u, v, w: (graph.setdefault(u, []).append((v, w)), graph.setdefault(v, []).append((u, w)))
    sub = {}
    for k in segs:
        ts = sorted(cuts[k])
        for t0, t1 in zip(ts, ts[1:]):
            add((k, t0), (k, t1), t1 - t0); sub[((k, t0), (k, t1))] = sub[((k, t1), (k, t0))] = (k, t0, t1)
    for u, v in links:
        if u[0] != "x" and u not in graph:  # an endpoint rounded onto an existing cut
            u = min(graph.get(u) and [u] or [(u[0], t) for t in cuts[u[0]]], key=lambda c: abs(c[1] - u[1]))
        if v[0] != "x" and v not in graph:
            v = min([(v[0], t) for t in cuts[v[0]]], key=lambda c: abs(c[1] - v[1]))
        add(u, v, 0.0)
    pad_node = {allx[k]["label"]: ("x", k) for k in idx if allx[k]["kind"] == "pad"}
    if end[0] not in pad_node or end[1] not in pad_node:
        return None
    src, dst = pad_node[end[0]], pad_node[end[1]]
    dist, prev, heap = {src: 0.0}, {}, [(0.0, 0, src)]
    n = 0
    while heap:
        d, _, u = heapq.heappop(heap)
        if u == dst:
            break
        if d > dist.get(u, math.inf):
            continue
        for v, w in graph.get(u, ()):
            if d + w < dist.get(v, math.inf):
                dist[v] = d + w; prev[v] = u; n += 1; heapq.heappush(heap, (d + w, n, v))
    if dst not in dist:
        return None
    path, u = [], dst
    while u in prev:
        if (prev[u], u) in sub:
            k, t0, t1 = sub[(prev[u], u)]; it = allx[k]; a, b = it["core"][1], it["core"][2]; la = math.dist(a, b)
            pt = lambda t: (a[0] + (b[0] - a[0]) * t / la, a[1] + (b[1] - a[1]) * t / la)
            path.append(dict(it, core=("seg", pt(t0), pt(t1))))
        u = prev[u]
    return dist[dst], path


def _auto_ends(allx, edges, net):
    pads = sorted(it["label"] for it in allx if it["net"] == net and it["kind"] == "pad")
    best = None
    for i, a in enumerate(pads):
        for b in pads[i + 1:]:
            r = _through(allx, edges, net, (a, b))
            if r and (best is None or r[0] > best[1][0]):
                best = ((a, b), r)
    return best


def _pairs(allx, edges, pairs, gap, max_uncoupled, ends, total=False):
    """Uncoupled = through-path (pair end pads) minus its coupled part, the larger of the two nets (signal.py rule)."""
    rows = []
    for p, n, *_ in pairs:
        segs = {x: [it for it in allx if it["net"] == x and it["kind"] in ("track", "arc")] for x in (p, n)}
        if not segs[p] or not segs[n]:
            continue
        length = {x: sum(math.dist(it["core"][1], it["core"][2]) for it in segs[x]) for x in (p, n)}
        thr, used = {}, {}
        for x in (p, n):
            if x in ends:
                r = _through(allx, edges, x, ends[x]); used[x] = list(ends[x])
            else:
                best = _auto_ends(allx, edges, x); r = best and best[1]; used[x] = list(best[0]) if best else None
            thr[x] = r
        if thr[p] is None or thr[n] is None:
            rows.append(_row("DiffPairsRouting", [p, n], [p, n], None, None, max_uncoupled, violation=True,
                             through_mm=None, ends=used, length_mm={x: round(length[x] / NM, 4) for x in (p, n)},
                             note="pair ends not joined by copper (or not found): see UnRoutedNet"))
            continue
        coupled = {x: sum(_coupled(a, b, gap) for a in thr[x][1] for b in thr[y][1] if a["layer"] == b["layer"])
                   for x, y in ((p, n), (n, p))}
        unc = {x: thr[x][0] - coupled[x] for x in (p, n)}
        uncoupled = max(unc.values())
        row = _row("DiffPairsRouting", [p, n], [p, n], None, uncoupled, max_uncoupled, ends=used,
                   length_mm={x: round(length[x] / NM, 4) for x in (p, n)},
                   through_mm={x: round(thr[x][0] / NM, 4) for x in (p, n)},
                   coupled_mm={x: round(coupled[x] / NM, 4) for x in (p, n)},
                   uncoupled_by_net_mm={x: round(unc[x] / NM, 4) for x in (p, n)},
                   skew_mm=round(abs(thr[p][0] - thr[n][0]) / NM, 4))
        if total:
            allc = sum(_coupled(a, b, gap) for a in segs[p] for b in segs[n] if a["layer"] == b["layer"])
            row["uncoupled_total_mm"] = round((max(length.values()) - allc) / NM, 4)
        row["violation"] = max_uncoupled is not None and uncoupled > max_uncoupled
        rows.append(row)
    return rows


def _coupled(a, b, gap):
    """Projected overlap of two parallel segments whose edge gap is within 10 % (+20 um) of the pair gap."""
    (a0, a1), (b0, b1) = (a["core"][1], a["core"][2]), (b["core"][1], b["core"][2])
    la = math.dist(a0, a1)
    if la == 0 or math.dist(b0, b1) == 0:
        return 0.0
    ux, uy = (a1[0] - a0[0]) / la, (a1[1] - a0[1]) / la
    if abs(ux * (b1[1] - b0[1]) - uy * (b1[0] - b0[0])) / math.dist(b0, b1) > 0.02:
        return 0.0
    off = abs(-uy * (b0[0] - a0[0]) + ux * (b0[1] - a0[1])) - a["r"] - b["r"]
    if off > gap * 1.1 + 20_000:
        return 0.0
    t = sorted(((b0[0] - a0[0]) * ux + (b0[1] - a0[1]) * uy, (b1[0] - a0[0]) * ux + (b1[1] - a0[1]) * uy))
    return max(0.0, min(la, t[1]) - max(0.0, t[0]))


# ---------------------------------------------------------------- reply
def _blocking(row):
    if row["class"] == "MinimumSolderMaskSliver":
        return row["blocking"]
    if row["class"] == "DiffPairsRouting":
        return row["violation"]
    return row.get("blocking", True)


def _severity(row):
    if row["measured_mm"] is None or row["required_mm"] is None:
        return 0.0
    if row.get("limit") == "max":
        return row["measured_mm"] - row["required_mm"]
    return row["required_mm"] - row["measured_mm"]


def _up(mm):
    """A deficit in mm rounded UP to 0.1 um: moving or widening by the printed number is enough."""
    return f"{math.ceil(round(mm * 1e4, 6)) / 1e4:g}"


def _hint(row):
    """HINTS-1 (H182): one short fix per violation row, naming the edit and its number (None for a passing row)."""
    cls, objs, m, need = row["class"], row["objects"], row["measured_mm"], row["required_mm"]
    a, b = (objs + [None, None])[:2]
    if cls == "Clearance" and m is not None and need is not None:
        return f"move {b} by >= {_up(need - m)} mm from {a} (gap {m:g} < {need:g} mm)"
    if cls == "Width" and row.get("neck") and m is not None and need is not None:
        return f"end {b} inside via {a} (side contact {m:g} < {need:g} mm) or move it clear"
    if cls == "NetAntennae" and row.get("end") == "free":
        return f"extend {a} to own-net copper or delete it (free end)"
    if cls == "NetAntennae" and row.get("contacts") == 1:
        return f"join via {a} to a 2nd own-net object (only 1 contact) or delete the via"
    if cls == "NetAntennae":
        return f"end a track of {row['nets'][0] if row['nets'] else ''} inside via {a} or delete the via"
    if cls == "Width" and m is not None and need is not None:
        if row.get("limit") == "max":
            return f"narrow {a} to <= {need:g} mm (now {m:g} mm)"
        return f"widen {a} to >= {need:g} mm (now {m:g} mm)"
    if cls == "HoleToHoleClearance" and m is not None and need is not None:
        return f"move {a} or {b} apart by >= {_up(need - m)} mm (hole gap {m:g} < {need:g} mm)"
    if cls == "ViasUnderSMD":
        n = len(row.get("vias") or [a])
        who = f"via {a}" if n == 1 else f"{n} vias ({a} worst)"
        by = "until clear (touching now)" if not m else f"by >= {_up(-m)} mm"
        return f"move {who} off pad {b} {by} (or list the pad in --via-in-pad-ok)"
    if cls == "ShortCircuit":
        return f"separate {b} from {a} (other net): move by >= {_up(-(m or 0))} mm plus the clearance"
    if cls == "MinimumSolderMaskSliver" and m is not None and need is not None:
        return f"move {b} by >= {_up(need - m)} mm from {a} (mask web {m:g} < {need:g} mm), or tent the via"
    if cls == "UnRoutedNet":
        return f"route {row['nets'][0] if row['nets'] else ''}: join {b} to {a} ({row.get('island_objects', 1)} object island)"
    if cls == "StalePour" and m is not None and need is not None:
        return (f"repour {row.get('pour', a)} (poured {m:g} < {need:g} mm from {b}: older rule or moved copper; "
                f"{row.get('objects_near', 1)} objects)")
    if cls == "DanglingVia":
        return f"connect via {a} to its net on >= 2 layers (touches {row.get('layers_touched', 0)}) or delete it"
    if cls == "DiffPairsRouting" and row.get("violation"):
        if m is None:
            return "join each pair net pad to pad first (see its UnRoutedNet rows)"
        return f"couple {a}/{b}: cut uncoupled length by >= {_up(m - need)} mm (now {m:g} > {need:g} mm)"
    return None


def _with_hints(rows):
    out = []
    for r in rows:
        h = _hint(r) if _blocking(r) or r.get("blocking") is False else None
        out.append(dict(r, hint=h) if h else r)
    return out


def report(result: dict[str, Any], *, top: int = 5, out: str | None = None, sources: dict[str, Any] | None = None) -> dict[str, Any]:
    rows = _with_hints(result["rows"])
    counts = {c: sum(1 for r in rows if r["class"] == c and (c != "DiffPairsRouting" or r["violation"]))
              for c in CLASSES}
    blocking = sum(1 for r in rows if _blocking(r))
    ranked = sorted((r for r in rows if _blocking(r)), key=lambda r: (CLASSES.index(r["class"]), -_severity(r)))
    top = max(0, min(int(top), TOP_MAX))
    cut = bool((result.get("coverage") or {}).get("truncated"))  # OFFCHK2B T1: an incomplete context is never clean
    undecided = result.get("undecided") or []  # PRIOOPEN1: native may judge these by an unresolved rule: never clean
    value = {"schema": SCHEMA, "version": VERSION, "units": "mm", "ok": blocking == 0 and not cut and not undecided,
             "blocking": blocking,
             "counts": {k: v for k, v in counts.items() if v}, "checked": result["stats"],
             "rules_mm": {k.removesuffix("_nm"): round(v / NM, 4) for k, v in result["rules"].items() if k.endswith("_nm")},
             "tented": result["tented"], "top": ranked[:top], "truncated": len(ranked) > top}
    if result.get("frame"):  # ORIGIN1: at_mm and labels are in this frame (board = as Altium shows them)
        value["frame"] = result["frame"]
        if result["frame"] == "board":
            value["board_origin_mm"] = [round(c / NM, 6) for c in result["origin"]]
        if result.get("frame_assumed"):
            value["frame_assumed"] = "a context states no frame: its pads are read in the copper (absolute) frame"
    if result.get("pad_resolution_nm") is not None:  # PADNM1B: 2.54 = exact IU context (1.1.0), 100 = 4-decimal mm columns
        value["pad_resolution_nm"] = result["pad_resolution_nm"]
    if result.get("plane_sources"):  # PLANEAUTO1: each plane net and where it came from (board data or --plane-net)
        value["plane_nets"] = result["plane_sources"]
    if result.get("coverage"):
        value["coverage"] = result["coverage"]
    if undecided:
        value["undecided"] = {"count": len(undecided), "rows": undecided[:top],
                              "why": "a higher-priority rule etch cannot resolve offline (unknown net class or "
                                     "expression) may judge these pairs; the rule shown would flag them. Pass the "
                                     "class members (a routing context with net_classes, or --net-classes) or read native DRC"}
    if result.get("disabled"):
        value["disabled_classes"] = result["disabled"]
    if result.get("notes"):
        value["notes"] = result["notes"]
    soft = {c: sum(1 for r in rows if r["class"] == c and r.get("blocking") is False) for c in CLASSES}
    if any(soft.values()):
        value["non_blocking"] = {k: v for k, v in soft.items() if v}
    keys = ("nets", "ends", "through_mm", "coupled_mm", "uncoupled_by_net_mm", "skew_mm", "uncoupled_total_mm")
    pairs = [dict({k: r[k] for k in keys if k in r}, uncoupled_mm=r["measured_mm"], violation=r["violation"])
             for r in rows if r["class"] == "DiffPairsRouting"]
    if pairs:
        value["diff_pairs"] = pairs
    if value["truncated"]:
        value["more"] = f"{len(ranked) - top} more rows: --out FILE writes every row (or --top N, max {TOP_MAX})"
    if sources:
        value["inputs"] = sources
    if out:
        full = dict(value, top=None, rows=rows, layers=result["layers"], planes=result["planes"])
        if undecided:
            full["undecided"] = dict(value["undecided"], rows=undecided)
        full.pop("top"); full.pop("more", None); full["truncated"] = False
        Path(out).write_text(json.dumps(full, indent=1, sort_keys=True) + "\n", encoding="utf-8")
        value["out"] = str(Path(out))
    return value


def parse_options(options: dict[str, Any]) -> dict[str, Any]:
    """CLI/MCP boundary: every length carries a unit (bare numbers refused with the etch_lengths codes)."""
    parsed = {}
    for key in LENGTH_OPTIONS:
        if options.get(key) is not None:
            parsed[key] = parse_length(options[key], key)
    for key in ("tented", "pad_pairs", "pair_total"):
        if options.get(key) is not None:
            parsed[key] = bool(options[key])
    for key in ("plane_net", "pair", "net", "via_in_pad_ok", "pair_end"):
        if options.get(key):
            value = options[key]
            parsed[key] = [value] if isinstance(value, str) else list(value)
    return parsed


def check_files(copper: Iterable[str], context: Iterable[str] = (), *, top: int = 5, out: str | None = None,
                host_contexts: Iterable[tuple[str, Any]] = (), **options: Any) -> dict[str, Any]:
    """One route for `etch copper check` and etch_copper_check. ``host_contexts``: (board, reply) pairs the CLI read
    itself (`--board`, etch_ops.read_complete: complete, never cut below COMPLETE_MAX rows); listed as ``host:<board>``."""
    copper = [copper] if isinstance(copper, str) else list(copper or [])
    context = [context] if isinstance(context, str) else list(context or [])
    if not copper:
        raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", "pass at least one copper file (pull-copper reply or IR)")
    rules_path, drc_path = options.pop("rules", None), options.pop("drc_options", None)
    if drc_path and not rules_path:
        raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", "--drc-options needs --rules (it marks rules the native "
                               "batch DRC does not run)")
    flags = [k for k in ("clearance", "hole_gap", "mask_sliver") if options.get(k) is not None]
    if rules_path and flags:
        raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", f"--rules sets the limits; drop "
                               f"{', '.join('--' + k.replace('_', '-') for k in flags)}")
    loaded = [_load(p, "copper") for p in copper]; ctx = [_load(p, "context") for p in context]
    sources = {"copper": [{"path": p, "sha256": h} for p, (_, h) in zip(copper, loaded)],
               "context": [{"path": p, "sha256": h} for p, (_, h) in zip(context, ctx)]}
    for board, reply in host_contexts:
        raw = json.dumps(reply, sort_keys=True).encode("utf-8")
        ctx.append((reply, hashlib.sha256(raw).hexdigest()))
        sources["context"].append({"path": f"host:{board}", "sha256": ctx[-1][1]})
    classes_path = options.pop("net_classes", None)
    # CLSNATIVE1 precedence: the context's net_classes (routing.context reads them natively) first; a class named in
    # --net-classes replaces that class's members (override); classes only in the context stay.
    classes = net_classes_of(v for v, _ in ctx)  # CLSCTX1: class members the context carries
    states = net_class_states_of(v for v, _ in ctx)  # NETCLASSEN1: enabled state per class (the file's wins below)
    if classes_path:
        cls_file = _load(classes_path, "net classes")
        extra = net_classes_of([cls_file[0]])
        states.update(net_class_states_of([cls_file[0]]))
        if not extra:
            raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", "--net-classes: no net class found (pass "
                                   "{\"net_classes\": {CLASS: [NET, ...]}} or a copper pull reply (etch pull))")
        classes.update(extra)
        sources["net_classes"] = {"path": classes_path, "sha256": cls_file[1]}
    if classes_path and not rules_path:
        raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", "--net-classes needs --rules (classes scope rules)")
    rule_set = None
    if rules_path:
        if not Path(rules_path).is_file():
            raise CopperCheckError("PATH_NOT_FOUND", f"rules: file not found: {Path(rules_path).resolve()}")
        drc = _load(drc_path, "drc options") if drc_path else None
        try:
            rule_set = drc_rules.load(rules_path, drc[0] if drc else None, classes,
                                      disabled_net_classes={k for k, on in states.items() if on is False})
        except drc_rules.RulesError as exc:
            raise CopperCheckError("COPPER_CHECK_INPUT_INVALID", str(exc)) from exc
        sources["rules"] = {"path": rules_path, "sha256": hashlib.sha256(Path(rules_path).read_bytes()).hexdigest()}
        if drc:
            sources["drc_options"] = {"path": drc_path, "sha256": drc[1]}
    result = check([v for v, _ in loaded], [v for v, _ in ctx], rule_set=rule_set, **parse_options(options))
    return report(result, top=top, out=out, sources=sources)
