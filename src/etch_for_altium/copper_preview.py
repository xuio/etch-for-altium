"""Offline copper preview: `etch copper preview` and the etch_copper_preview MCP tool (same function, same reply).

Reads what `etch copper check` reads (copper bundles with members + optional routing context) and, optionally, a
check reply (`etch copper check` stdout or its --out file). Writes one SVG of the whole copper (every primitive
carries data-id / data-net / data-layer; data-id equals the check's object labels) and PNG crops with a 1024 px
long edge: --region (four lengths with units, H169), --focus-net, --focus-violations (one crop per numbered marker).

Colours follow the Altium default scheme (owner rule: Altium colours everywhere, DRC shown like Altium): black
board, Top Layer red, Bottom Layer blue, Multi-Layer grey, DRC violations bright green over the offending
primitives. Mid layers use an etch palette (no pinned Altium default). Violation markers are numbered by the row's
position in the check reply (``rows`` of an --out file, else ``top``), 1-based, so marker N is row N.

Pixel mapping of every crop (reported per crop): px = (x_mm - region[0]) / mm_per_px,
py = (region[3] - y_mm) / mm_per_px (board y up, image y down).

--diff BEFORE AFTER (diff, diff_files) draws two copper states per layer in the same mm frame: unchanged copper
dimmed, added green, removed red, moved/changed amber (old place as a faint ghost); an object of the same net and
kind that only shifted (<= --max-move, default 2 mm) is "moved" with its largest anchor shift in mm, never
added+removed. --html adds one self-contained owner page (inline SVG per layer, table of changed objects)."""
from __future__ import annotations

import hashlib
import json
import re
from html import escape
from pathlib import Path
from typing import Any, Iterable

from . import copper_check, copper_ir
from .copper_ir import CopperInputError
from .etch_lengths import parse_length, parse_length_list

SCHEMA = "org.etch.pcb-copper-preview"
VERSION = 1
NM = copper_check.NM
CROP_PX = 1024
MAX_CROPS = 20
DEFAULT_MARGIN_NM = 1_000_000
BACKGROUND = "#000000"
DRC_COLOUR = "#00FF00"
GRID_COLOUR = "#3A3A3A"
HOLE_COLOUR = "#3C3C3C"
LAYER_COLOURS = {"Top Layer": "#FF0000", "Bottom Layer": "#0000FF", "Multi-Layer": "#C0C0C0"}
MID_PALETTE = ("#FFFF00", "#00FF00", "#00FFFF", "#FF00FF", "#FF8000", "#8000FF", "#808000", "#008080")
GRID_STEPS_MM = (0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100)


class CopperPreviewError(CopperInputError):
    pass


def colour(layer: str, layers: list[str]) -> str:
    """Altium default colour of a layer; mid layers by their position in the stack (etch palette)."""
    if layer in LAYER_COLOURS:
        return LAYER_COLOURS[layer]
    mids = [name for name in layers if name not in LAYER_COLOURS]
    return MID_PALETTE[(mids.index(layer) if layer in mids else len(mids)) % len(MID_PALETTE)]


def _f(v_nm: float) -> str:
    return f"{v_nm / NM:.4f}".rstrip("0").rstrip(".") or "0"


def _scene(copper: list[Any], context: list[Any]) -> dict[str, Any]:
    ctx = copper_check._context(context)
    layers = ctx["layers"] or ["Top Layer", "Bottom Layer"]
    by_net = copper_check._copper(copper, None)
    prims = [p for net, members in sorted(by_net.items()) for k, m in enumerate(members)
             if (p := _prim(net, k, m, layers)) is not None]
    prims += _pads(ctx)
    return {"layers": layers, "prims": prims, "nets": sorted({p["net"] for p in prims if p["net"]}),
            "pad_resolution_nm": ctx.get("pad_resolution_nm")}


def _prim(net: str, k: int, m: dict[str, Any], layers: list[str]) -> dict[str, Any] | None:
    """Drawable primitive of copper member ``k`` of ``net`` (id = the check's object label); None for other kinds."""
    kind = m.get("kind")
    if kind == "via":
        at = tuple(m["at_nm"])
        span = copper_check._span(layers, m.get("start_layer"), m.get("stop_layer"))
        p = {"kind": "via", "id": f"{net}:via@{at[0] / NM:.3f},{at[1] / NM:.3f}", "net": net, "layer": "Multi-Layer",
             "layers": span, "at": at, "r": m["diameter_nm"] / 2, "hole": m["hole_diameter_nm"] / 2}
    elif kind in ("track", "arc"):
        pts = ([tuple(m["start_nm"]), tuple(m["end_nm"])] if kind == "track"
               else [tuple(q) for q in copper_check._arc_points(m)])
        p = {"kind": kind, "id": f"{net}:{kind}#{k}", "net": net, "layer": m["layer"], "pts": pts, "r": m["width_nm"] / 2}
    else:
        return None
    p["bbox"] = _bbox(p)
    return p


def _pads(ctx: dict[str, Any]) -> list[dict[str, Any]]:
    out = []
    for ref, p in sorted(ctx["pads"].items()):
        q = {"kind": "pad", "id": ref, "net": p["net"], "layer": p["layer"], "core": p["core"], "r": p["r"],
             "name": ref.rsplit(".", 1)[-1], "size": p["size"]}
        q["bbox"] = _bbox(q)
        out.append(q)
    return out


def _bbox(p):
    r = p["r"]
    if p["kind"] == "via":
        x, y = p["at"]; return (x - r, y - r, x + r, y + r)
    if p["kind"] == "pad":
        c = p["core"]
        if c[0] == "rect":
            return (c[1][0], c[1][1], c[1][2], c[1][3])
        pts = [c[1], c[2]]
    else:
        pts = p["pts"]
    xs = [q[0] for q in pts]; ys = [q[1] for q in pts]
    return (min(xs) - r, min(ys) - r, max(xs) + r, max(ys) + r)


def _union(boxes):
    boxes = list(boxes)
    return (min(b[0] for b in boxes), min(b[1] for b in boxes), max(b[2] for b in boxes), max(b[3] for b in boxes))


def _violations(check_value: Any) -> list[dict[str, Any]]:
    if check_value is None:
        return []
    if not isinstance(check_value, dict) or check_value.get("schema") != copper_check.SCHEMA:
        raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", f"--check: not an {copper_check.SCHEMA} reply")
    rows = check_value.get("rows") if check_value.get("rows") is not None else check_value.get("top") or []
    return [dict(row, n=n) for n, row in enumerate(rows, 1)]


def _visible(p, layers):
    if layers is None:
        return True
    if p["kind"] == "via":
        return bool(set(p["layers"]) & set(layers))
    return p["layer"] in layers or p["layer"] == "Multi-Layer"


def _element(p, fill, extra=""):
    attrs = f'data-id="{escape(p["id"])}" data-net="{escape(p["net"] or "")}" data-layer="{escape(p["layer"])}"{extra}'
    if p["kind"] == "via":
        x, y = p["at"]
        return f'<circle cx="{_f(x)}" cy="{_f(-y)}" r="{_f(p["r"])}" fill="{fill}" {attrs}/>'
    if p["kind"] == "pad" and p["core"][0] == "rect":
        l, b, r, t = p["core"][1]
        return f'<rect x="{_f(l)}" y="{_f(-t)}" width="{_f(r - l)}" height="{_f(t - b)}" fill="{fill}" {attrs}/>'
    pts = [p["core"][1], p["core"][2]] if p["kind"] == "pad" else p["pts"]
    if pts[0] == pts[-1] and len(pts) == 2:
        return f'<circle cx="{_f(pts[0][0])}" cy="{_f(-pts[0][1])}" r="{_f(p["r"])}" fill="{fill}" {attrs}/>'
    line = " ".join(f"{_f(x)},{_f(-y)}" for x, y in pts)
    return (f'<polyline points="{line}" fill="none" stroke="{fill}" stroke-width="{_f(2 * p["r"])}" '
            f'stroke-linecap="round" stroke-linejoin="round" {attrs}/>')


def _grid_step(span_mm: float) -> float:
    return next((s for s in GRID_STEPS_MM if span_mm / s <= 16), GRID_STEPS_MM[-1])


def _frame(view: tuple[float, float, float, float], long_edge: int) -> tuple[list[str], float]:
    """Opening <svg> (mm frame, board y up), black board and mm grid of ``view``; returns the lines and nm/px."""
    x0, y0, x1, y1 = view
    w, h = x1 - x0, y1 - y0
    px = max(w, h) / long_edge  # nm per pixel
    wpx, hpx = (long_edge, max(1, round(long_edge * h / w))) if w >= h else (max(1, round(long_edge * w / h)), long_edge)
    out = [f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{_f(x0)} {_f(-y1)} {_f(w)} {_f(h)}" '
           f'width="{wpx}" height="{hpx}" data-units="mm">',
           f'<rect x="{_f(x0)}" y="{_f(-y1)}" width="{_f(w)}" height="{_f(h)}" fill="{BACKGROUND}"/>']
    step = _grid_step(max(w, h) / NM) * NM
    out.append(f'<g class="grid" stroke="{GRID_COLOUR}" stroke-width="{_f(px)}" data-step-mm="{_f(step)}">')
    k = -(-x0 // step)
    while k * step <= x1:
        out.append(f'<line x1="{_f(k * step)}" y1="{_f(-y1)}" x2="{_f(k * step)}" y2="{_f(-y0)}"/>'); k += 1
    k = -(-y0 // step)
    while k * step <= y1:
        out.append(f'<line x1="{_f(x0)}" y1="{_f(-k * step)}" x2="{_f(x1)}" y2="{_f(-k * step)}"/>'); k += 1
    out.append("</g>")
    return out, px


def render_svg(scene: dict[str, Any], view: tuple[float, float, float, float], violations: list[dict[str, Any]],
               *, layers: list[str] | None = None, long_edge: int = CROP_PX) -> str:
    """SVG of ``view`` (nm, x0 y0 x1 y1); strokes for grid/markers sized in pixels of a ``long_edge`` image."""
    out, px = _frame(view, long_edge)
    order = list(reversed(scene["layers"]))
    flagged: dict[str, list[int]] = {}
    for v in violations:
        for obj in v.get("objects") or []:
            flagged.setdefault(str(obj), []).append(v["n"])
    shown = [p for p in scene["prims"] if _visible(p, layers)]
    rank = {name: i for i, name in enumerate(order)}
    shown.sort(key=lambda p: (p["kind"] in ("pad", "via"), p["layer"] == "Multi-Layer", rank.get(p["layer"], -1)))
    out.append('<g class="copper">')
    for p in shown:
        out.append(_element(p, colour(p["layer"], scene["layers"])))
        if p["kind"] == "via":
            x, y = p["at"]
            out.append(f'<circle cx="{_f(x)}" cy="{_f(-y)}" r="{_f(p["hole"])}" fill="{HOLE_COLOUR}"/>')
    out.append("</g>")
    hits = [p for p in shown if p["id"] in flagged]
    if hits:
        out.append(f'<g class="drc" opacity="0.6">')
        out += [_element(p, DRC_COLOUR, f' data-violation="{",".join(map(str, flagged[p["id"]]))}"') for p in hits]
        out.append("</g>")
    out.append('<g class="pad-names" fill="#FFFFFF" text-anchor="middle" dominant-baseline="central" '
               'font-family="sans-serif">')
    for p in shown:
        if p["kind"] != "pad":
            continue
        size = min(p["size"]) * 0.6
        if size / px < 5:
            continue
        b = p["bbox"]
        out.append(f'<text x="{_f((b[0] + b[2]) / 2)}" y="{_f(-(b[1] + b[3]) / 2)}" font-size="{_f(size)}" '
                   f'data-pad="{escape(p["id"])}">{escape(p["name"])}</text>')
    out.append("</g>")
    out.append(f'<g class="violations" fill="none" stroke="{DRC_COLOUR}" stroke-width="{_f(2 * px)}">')
    for v in violations:
        if not v.get("at_mm"):
            continue
        x, y = (round(c * NM) for c in v["at_mm"])
        out.append(f'<circle cx="{_f(x)}" cy="{_f(-y)}" r="{_f(10 * px)}" data-row="{v["n"]}" '
                   f'data-class="{escape(str(v.get("class")))}"/>')
        out.append(f'<text x="{_f(x + 12 * px)}" y="{_f(-y - 12 * px)}" fill="{DRC_COLOUR}" stroke="none" '
                   f'font-size="{_f(16 * px)}" font-family="sans-serif" data-row="{v["n"]}">{v["n"]}</text>')
    out.append("</g></svg>")
    return "\n".join(out) + "\n"


def _safe(name: str) -> str:
    return re.sub(r"[^A-Za-z0-9_.-]+", "_", name) or "net"


def _square(box, margin):
    """Grow ``box`` by ``margin`` (nm)."""
    return (box[0] - margin, box[1] - margin, box[2] + margin, box[3] + margin)


def _load(path: str, what: str) -> tuple[Any, str]:
    p = Path(path)
    if not p.is_file():
        raise CopperPreviewError("COPPER_PREVIEW_INPUT_NOT_FOUND", f"{what}: no file at {p.resolve()}")
    data = p.read_bytes()
    try:
        return json.loads(data), hashlib.sha256(data).hexdigest()
    except ValueError as exc:
        raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", f"{what} {path}: not JSON ({exc})") from exc


def preview(copper: list[Any], context: list[Any] = (), check_value: Any = None, *, out_dir: str,
            region: tuple[int, int, int, int] | None = None, focus_net: Iterable[str] = (),
            focus_violations: bool = False, layers: Iterable[str] = (), margin: int = DEFAULT_MARGIN_NM,
            long_edge: int = CROP_PX, rasterize: bool = True) -> dict[str, Any]:
    """Write preview.svg (whole copper) + one SVG/PNG pair per crop under ``out_dir``; lengths in nm."""
    try:
        scene = _scene(list(copper), list(context))
    except copper_check.CopperCheckError as exc:
        raise CopperPreviewError(exc.code.replace("COPPER_CHECK", "COPPER_PREVIEW"), str(exc)) from exc
    if not scene["prims"]:
        raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "nothing to draw (no copper members, no context pads)")
    layers = list(layers) or None
    unknown = sorted(set(layers or ()) - set(scene["layers"]) - {"Multi-Layer"})
    if unknown:
        raise CopperPreviewError("COPPER_PREVIEW_LAYER_UNKNOWN", f"--layer {', '.join(unknown)}: not in the stack "
                                 f"({', '.join(scene['layers'])})")
    violations = _violations(check_value)
    outdir = Path(out_dir); outdir.mkdir(parents=True, exist_ok=True)
    extent = _square(_union(p["bbox"] for p in scene["prims"]), margin)
    svg = outdir / "preview.svg"
    svg.write_text(render_svg(scene, extent, violations, layers=layers, long_edge=long_edge), encoding="utf-8")
    crops: list[tuple[str, tuple, dict[str, Any]]] = []
    notes: list[str] = []
    if region is not None:
        x0, y0, x1, y1 = region
        if x1 <= x0 or y1 <= y0:
            raise CopperPreviewError("COPPER_PREVIEW_REGION_INVALID", "--region x1,y1,x2,y2 needs x2 > x1 and y2 > y1")
        crops.append(("region", tuple(region), {"focus": "region"}))
    for net in focus_net:
        boxes = [p["bbox"] for p in scene["prims"] if p["net"] == net]
        if not boxes:
            raise CopperPreviewError("COPPER_PREVIEW_NET_UNKNOWN", f"--focus-net {net}: no copper or pads on that net")
        crops.append((f"net-{_safe(net)}", _square(_union(boxes), margin), {"focus": "net", "net": net}))
    if focus_violations:
        marked = [v for v in violations if v.get("at_mm")]
        if not marked:
            notes.append("--focus-violations: no check rows with a location (pass --check)")
        for v in marked[:MAX_CROPS]:
            x, y = (round(c * NM) for c in v["at_mm"])
            crops.append((f"v{v['n']}", (x - margin, y - margin, x + margin, y + margin),
                          {"focus": "violation", "row": v["n"], "class": v.get("class")}))
        if len(marked) > MAX_CROPS:
            notes.append(f"--focus-violations: first {MAX_CROPS} of {len(marked)} rows cropped")
    if not crops:
        crops.append(("overview", extent, {"focus": "all"}))
    from . import etch_svg_raster
    records = []
    for name, view, meta in crops:
        csvg = outdir / f"{name}.svg"
        csvg.write_text(render_svg(scene, view, violations, layers=layers, long_edge=long_edge), encoding="utf-8")
        rec = dict(meta, name=name, svg=str(csvg), region_mm=[round(c / NM, 4) for c in view],
                   mm_per_px=round(max(view[2] - view[0], view[3] - view[1]) / long_edge / NM, 6))
        if rasterize:
            raster = etch_svg_raster.rasterize(csvg, outdir / f"{name}.png", long_edge)
            if raster.get("backend"):
                rec.update(png=str(outdir / f"{name}.png"), width_px=raster["width"], height_px=raster["height"])
            else:
                rec["png"] = None; notes.append(f"{name}: no PNG ({raster['reason']})")
        records.append(rec)
    kinds = [p["kind"] for p in scene["prims"] if _visible(p, layers)]
    value = {"schema": SCHEMA, "version": VERSION, "units": "mm", "svg": str(svg),
             "extent_mm": [round(c / NM, 4) for c in extent], "layers": layers or scene["layers"],
             "colours": {name: colour(name, scene["layers"]) for name in scene["layers"] + ["Multi-Layer"]},
             "drc_colour": DRC_COLOUR, "counts": {k: kinds.count(k) for k in ("track", "arc", "via", "pad") if k in kinds},
             "violations": len(violations), "markers": sum(1 for v in violations if v.get("at_mm")), "crops": records,
             "pixel_map": "px = (x_mm - region_mm[0]) / mm_per_px; py = (region_mm[3] - y_mm) / mm_per_px"}
    if scene.get("pad_resolution_nm") is not None:  # PADNM1B: 2.54 = exact IU context (1.1.0), 100 = mm columns
        value["pad_resolution_nm"] = scene["pad_resolution_nm"]
    if notes:
        value["notes"] = notes
    return value


def preview_files(copper: Iterable[str], context: Iterable[str] = (), *, out_dir: str, check: str | None = None,
                  region: str | None = None, focus_net: Iterable[str] = (), focus_violations: bool = False,
                  layer: Iterable[str] = (), margin: str | None = None, rasterize: bool = True) -> dict[str, Any]:
    """One route for `etch copper preview` and etch_copper_preview; lengths carry units (H169)."""
    copper = [copper] if isinstance(copper, str) else list(copper or [])
    context = [context] if isinstance(context, str) else list(context or [])
    focus_net = [focus_net] if isinstance(focus_net, str) else list(focus_net or [])
    layer = [layer] if isinstance(layer, str) else list(layer or [])
    if not copper:
        raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "pass at least one copper file (pull-copper reply or IR)")
    if not out_dir:
        raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "--out DIR is required (SVG and PNG files go there)")
    box = tuple(parse_length_list(region, "region", 4)) if region is not None else None
    pad = parse_length(margin, "margin") if margin is not None else DEFAULT_MARGIN_NM
    loaded = [_load(p, "copper") for p in copper]; ctx = [_load(p, "context") for p in context]
    chk = _load(check, "check") if check else None
    value = preview([v for v, _ in loaded], [v for v, _ in ctx], chk[0] if chk else None, out_dir=out_dir,
                    region=box, focus_net=focus_net, focus_violations=focus_violations, layers=layer, margin=pad,
                    rasterize=rasterize)
    value["inputs"] = {"copper": [{"path": p, "sha256": h} for p, (_, h) in zip(copper, loaded)],
                       "context": [{"path": p, "sha256": h} for p, (_, h) in zip(context, ctx)]}
    if chk:
        value["inputs"]["check"] = {"path": check, "sha256": chk[1]}
    return value


# ---------------------------------------------------------------- diff (`etch copper preview --diff BEFORE AFTER`)
DIFF_SCHEMA = "org.etch.pcb-copper-preview-diff"
DIFF_CLASSES = ("added", "removed", "moved", "changed", "unchanged")
DIFF_COLOURS = {"added": "#00E000", "removed": "#FF3030", "moved": "#FFB000", "changed": "#FFB000"}
DIM_OPACITY = "0.3"
GHOST_OPACITY = "0.35"
DEFAULT_MAX_MOVE_NM = 2 * NM
MAX_REPLY_CHANGES = 50
CONTEXT_SCHEMA = "org.etch.pcb-routing-context"


def _is_context(value: Any) -> bool:
    if not isinstance(value, dict):
        return False
    if value.get("schema") == CONTEXT_SCHEMA:
        return True
    return "resources" not in value and "copper" not in value and bool(set(value) & copper_check.CONTEXT_KEYS)


def _copper_side(value: Any, side: str) -> dict[str, list[dict[str, Any]]]:
    """net -> members, run through the pull normalizer (split pieces / reversed endpoints compare equal)."""
    out: dict[str, list[dict[str, Any]]] = {}
    for res in copper_ir._rows(value, side):
        if "members" not in res:
            raise CopperPreviewError("COPPER_PULL_SUMMARY_ONLY", f"--diff {side}: resource {res.get('net')} has no "
                                     "members; pull again with --members")
        net = res.get("net") or copper_ir.parse_address(res["address"])
        out[net] = list(copper_ir._renormalize(dict(res, address=res.get("address") or copper_ir.address(net)))["members"])
    return out


def _apply_plan(before: dict[str, list[dict[str, Any]]], plan: dict[str, Any], notes: list[str]):
    """The copper the plan leaves: add/update/remove deltas, drift ops as their revert unless resolved adopt."""
    after = {net: list(members) for net, members in before.items()}
    missing = unresolved = 0
    for op in plan.get("ops") or []:
        if op.get("op") == "drift":
            if op.get("resolution") == "adopt":
                continue
            unresolved += op.get("resolution") is None
            delta = op.get("revert") or {}
        else:
            delta = op
        net = copper_ir.parse_address(op["address"])
        members = after.get(net, [])
        keys = [copper_ir._sort_key(m) for m in members]
        for m in delta.get("remove_members") or []:
            k = copper_ir._sort_key(m)
            if k in keys:
                i = keys.index(k); keys.pop(i); members.pop(i)
            else:
                missing += 1
        members = members + list(delta.get("add_members") or [])
        if members:
            after[net] = members
        else:
            after.pop(net, None)
    if missing:
        notes.append(f"plan: {missing} remove member(s) not in BEFORE (plan made against other copper?)")
    if unresolved:
        notes.append(f"plan: {unresolved} unresolved drift op(s) drawn as revert (Altium := desired)")
    return after


def _attrs(m: dict[str, Any]) -> tuple:
    if m["kind"] == "via":
        return (m["diameter_nm"], m["hole_diameter_nm"], m.get("start_layer"), m.get("stop_layer"),
                bool(m.get("tent_top")), bool(m.get("tent_bottom")))
    return (m["layer"], m["width_nm"])


def _arc_ends(m: dict[str, Any]) -> list[tuple[float, float]]:
    import math
    cx, cy = m["center_nm"]; r = m["radius_nm"]
    a0 = math.radians(m["start_angle_udeg"] / 1e6); sweep = math.radians(_sweep_udeg(m) / 1e6)
    return [(cx + r * math.cos(a), cy + r * math.sin(a)) for a in (a0, a0 + sweep / 2, a0 + sweep)]


def _sweep_udeg(m: dict[str, Any]) -> int:
    return ((m["end_angle_udeg"] - m["start_angle_udeg"]) % copper_ir.FULL_TURN_UDEG) or copper_ir.FULL_TURN_UDEG


def _anchors(m: dict[str, Any]) -> list[tuple[float, float]]:
    if m["kind"] == "via":
        return [tuple(m["at_nm"])]
    if m["kind"] == "track":
        return [tuple(m["start_nm"]), tuple(m["end_nm"])]
    return _arc_ends(m)


def _key(m: dict[str, Any]) -> tuple:
    if m["kind"] == "arc":
        geo = (tuple(m["center_nm"]), m["radius_nm"], m["start_angle_udeg"] % copper_ir.FULL_TURN_UDEG, _sweep_udeg(m))
    else:
        geo = tuple(sorted(_anchors(m)))
    return (m["kind"], _attrs(m), geo)


def _displacement(b: dict[str, Any], a: dict[str, Any]) -> float:
    """Largest anchor shift (nm) between two members, endpoint order free."""
    import math
    p, q = _anchors(b), _anchors(a)
    return min(max(math.dist(u, v) for u, v in zip(p, qq)) for qq in (q, q[::-1]))


def _length(m: dict[str, Any] | None) -> float:
    import math
    if m is None or m["kind"] == "via":
        return 0.0
    if m["kind"] == "track":
        return math.dist(m["start_nm"], m["end_nm"])
    return m["radius_nm"] * math.radians(_sweep_udeg(m) / 1e6)


def _size(m: dict[str, Any]) -> float:
    return m["diameter_nm"] if m["kind"] == "via" else m["width_nm"]


def classify(before: dict[str, list[dict[str, Any]]], after: dict[str, list[dict[str, Any]]], layers: list[str],
             max_move: int = DEFAULT_MAX_MOVE_NM) -> list[dict[str, Any]]:
    """One row per object: unchanged (identical), moved (same net/kind/layer/width, shifted <= max_move), changed
    (same net/kind within max_move, other width/layer/via span), removed, added. Rows carry the drawn primitives
    under ``_b`` / ``_a`` (stripped from replies)."""
    rows: list[dict[str, Any]] = []
    r4 = lambda nm: round(nm / NM, 4)
    for net in sorted(set(before) | set(after)):
        bs, as_ = list(enumerate(before.get(net, []))), list(enumerate(after.get(net, [])))
        pool: dict[tuple, list[int]] = {}
        for k, m in bs:
            pool.setdefault(_key(m), []).append(k)
        pairs: list[tuple[str, int | None, int | None, float]] = []
        used_b: set[int] = set(); used_a: set[int] = set()
        for j, m in as_:
            ks = pool.get(_key(m))
            if ks:
                i = ks.pop(0); used_b.add(i); used_a.add(j); pairs.append(("unchanged", i, j, 0.0))
        cands = sorted((_attrs(mb) != _attrs(ma), d, i, j) for i, mb in bs if i not in used_b
                       for j, ma in as_ if j not in used_a and ma["kind"] == mb["kind"]
                       and (d := _displacement(mb, ma)) <= max_move)
        for other, d, i, j in cands:
            if i not in used_b and j not in used_a:
                used_b.add(i); used_a.add(j); pairs.append(("changed" if other else "moved", i, j, d))
        pairs += [("removed", i, None, 0.0) for i, _ in bs if i not in used_b]
        pairs += [("added", None, j, 0.0) for j, _ in as_ if j not in used_a]
        for cls, i, j, d in pairs:
            mb = before[net][i] if i is not None else None
            ma = after[net][j] if j is not None else None
            pb = _prim(net, i, mb, layers) if mb else None
            pa = _prim(net, j, ma, layers) if ma else None
            p = pa or pb
            row = {"class": cls, "net": net, "kind": p["kind"], "layer": p["layer"],
                   "before_id": pb["id"] if pb else None, "after_id": pa["id"] if pa else None,
                   "length_before_mm": r4(_length(mb)), "length_after_mm": r4(_length(ma)),
                   "length_delta_mm": r4(_length(ma) - _length(mb)), "_b": pb, "_a": pa}
            if cls in ("moved", "changed"):
                row["displacement_mm"] = r4(d)
                if pb["layer"] != pa["layer"]:
                    row["layer_before"] = pb["layer"]
            if cls == "changed":
                row["width_before_mm"], row["width_after_mm"] = r4(_size(mb)), r4(_size(ma))
            rows.append(row)
    return rows


def _on_layer(p: dict[str, Any], layer: str) -> bool:
    if p["kind"] == "via":
        return layer in p["layers"]
    return p["layer"] in (layer, "Multi-Layer")


def render_diff_svg(rows: list[dict[str, Any]], pads: list[dict[str, Any]], layer: str, stack: list[str],
                    view: tuple[float, float, float, float], *, long_edge: int = CROP_PX) -> str:
    """One layer of a copper diff in the preview's mm frame: pads and unchanged copper dimmed in the layer colour,
    removed red, the old place of moved/changed objects as an amber ghost, added green, moved/changed amber."""
    out, px = _frame(view, long_edge)
    base = colour(layer, stack)
    out.append(f'<g class="unchanged" opacity="{DIM_OPACITY}">')
    out += [_element(p, base, ' data-diff="context"') for p in pads if _on_layer(p, layer)]
    out += [_element(r["_a"], base, ' data-diff="unchanged"') for r in rows
            if r["class"] == "unchanged" and _on_layer(r["_a"], layer)]
    out.append("</g>")
    ghosts = [r for r in rows if r["class"] in ("moved", "changed") and _on_layer(r["_b"], layer)]
    out.append(f'<g class="moved-from" opacity="{GHOST_OPACITY}">')
    out += [_element(r["_b"], DIFF_COLOURS[r["class"]], f' data-diff="{r["class"]}-from"') for r in ghosts]
    out.append("</g>")
    for cls in ("removed", "added", "moved", "changed"):
        side = "_b" if cls == "removed" else "_a"
        shown = [r for r in rows if r["class"] == cls and _on_layer(r[side], layer)]
        out.append(f'<g class="{cls}">')
        for r in shown:
            extra = f' data-diff="{cls}"'
            if r.get("displacement_mm") is not None:
                extra += f' data-from="{escape(r["before_id"])}" data-displacement-mm="{r["displacement_mm"]}"'
            out.append(_element(r[side], DIFF_COLOURS[cls], extra))
        out.append("</g>")
    out.append("</svg>")
    return "\n".join(out) + "\n"


def _summary(counts: dict[str, int], max_disp: float) -> str:
    moved = f"{counts['moved']} moved" + (f" (max {max_disp:g} mm)" if counts["moved"] else "")
    return (f"{counts['added']} added, {counts['removed']} removed, {moved}, {counts['changed']} changed, "
            f"{counts['unchanged']} unchanged")


HTML_COLUMNS = ("class", "net", "layer", "kind", "length_before_mm", "length_after_mm", "length_delta_mm",
                "displacement_mm", "before_id", "after_id")


def _html(summary: str, svgs: list[tuple[str, str]], changes: list[dict[str, Any]], inputs: dict[str, Any]) -> str:
    """One self-contained owner page: summary line, one inline SVG per layer, the table of changed objects."""
    css = ("body{font-family:sans-serif;background:#111;color:#eee;margin:1em}svg{max-width:100%;height:auto}"
           "table{border-collapse:collapse;font-size:12px}td,th{border:1px solid #444;padding:2px 6px}"
           + "".join(f"tr[data-class={c}] td:first-child{{color:{v}}}" for c, v in DIFF_COLOURS.items()))
    legend = " ".join(f'<span style="color:{v}">{c}</span>' for c, v in DIFF_COLOURS.items())
    src = " / ".join(f"{k}: {escape(Path(v['path']).name)} ({v['kind']}, {v['sha256'][:12]})"
                     for k, v in inputs.items() if isinstance(v, dict))
    page = ["<!doctype html>", '<html><head><meta charset="utf-8"><title>Copper diff</title>',
            f"<style>{css}</style></head><body>", "<h1>Copper diff</h1>",
            f'<p class="summary">{escape(summary)}</p>', f"<p>{src}</p>",
            f"<p>{legend}; unchanged copper and pads dimmed in the layer colour</p>"]
    for layer, svg in svgs:
        page += [f'<section data-layer="{escape(layer)}"><h2>{escape(layer)}</h2>', svg, "</section>"]
    page.append("<h2>Changed objects (mm)</h2><table><thead><tr><th>#</th>"
                + "".join(f"<th>{c}</th>" for c in HTML_COLUMNS) + "</tr></thead><tbody>")
    for n, r in enumerate(changes, 1):
        cells = "".join(f"<td>{escape('' if r.get(c) is None else str(r.get(c)))}</td>" for c in HTML_COLUMNS)
        page.append(f'<tr data-class="{r["class"]}"><td>{n}</td>{cells}</tr>')
    page.append("</tbody></table></body></html>")
    return "\n".join(page) + "\n"


def diff(before: Any, after: Any, context: list[Any] = (), *, out_dir: str,
         region: tuple[int, int, int, int] | None = None, layers: Iterable[str] = (), margin: int = DEFAULT_MARGIN_NM,
         max_move: int = DEFAULT_MAX_MOVE_NM, html: bool = False, long_edge: int = CROP_PX,
         rasterize: bool = True) -> dict[str, Any]:
    """Per-layer diff render of two copper states (BEFORE: copper or a routing context = no copper; AFTER: copper
    or an `etch plan-copper` plan applied to BEFORE); lengths in nm."""
    notes: list[str] = []
    contexts = list(context)
    kinds = {}
    try:
        if _is_context(before):
            contexts.append(before); b, kinds["before"] = {}, "context"
        else:
            b, kinds["before"] = _copper_side(before, "before"), "copper"
        if isinstance(after, dict) and after.get("schema") == copper_ir.PLAN_SCHEMA:
            a, kinds["after"] = _apply_plan(b, after, notes), "plan"
        elif _is_context(after):
            raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "--diff AFTER is a routing context; pass copper "
                                     "(pull reply, desired bundle) or a copper plan")
        else:
            a, kinds["after"] = _copper_side(after, "after"), "copper"
        ctx = copper_check._context(contexts)
    except CopperInputError as exc:
        if isinstance(exc, CopperPreviewError):
            raise
        raise CopperPreviewError(exc.code.replace("COPPER_CHECK", "COPPER_PREVIEW"), str(exc)) from exc
    stack = ctx["layers"] or ["Top Layer", "Bottom Layer"]
    rows = classify(b, a, stack, max_move)
    pads = _pads(ctx)
    prims = [p for r in rows for p in (r["_a"], r["_b"]) if p] + pads
    if not prims:
        raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "nothing to draw (no copper on either side, no pads)")
    want = list(layers) or None
    unknown = sorted(set(want or ()) - set(stack))
    if unknown:
        raise CopperPreviewError("COPPER_PREVIEW_LAYER_UNKNOWN", f"--layer {', '.join(unknown)}: not in the stack "
                                 f"({', '.join(stack)})")
    if region is not None and (region[2] <= region[0] or region[3] <= region[1]):
        raise CopperPreviewError("COPPER_PREVIEW_REGION_INVALID", "--region x1,y1,x2,y2 needs x2 > x1 and y2 > y1")
    view = tuple(region) if region is not None else _square(_union(p["bbox"] for p in prims), margin)
    outdir = Path(out_dir); outdir.mkdir(parents=True, exist_ok=True)
    counts = {c: sum(1 for r in rows if r["class"] == c) for c in DIFF_CLASSES}
    changes = [r for r in rows if r["class"] != "unchanged"]
    max_disp = max((r["displacement_mm"] for r in rows if r["class"] == "moved"), default=0.0)
    from . import etch_svg_raster
    layer_recs, svgs = [], []
    for layer in stack:
        if want is not None and layer not in want:
            continue
        on = [r for r in rows if any(p and _on_layer(p, layer) for p in (r["_a"], r["_b"]))]
        if not on and not any(_on_layer(p, layer) for p in pads):
            continue
        svg = render_diff_svg(rows, pads, layer, stack, view, long_edge=long_edge)
        path = outdir / f"diff-{_safe(layer)}.svg"; path.write_text(svg, encoding="utf-8")
        rec = {"layer": layer, "svg": str(path),
               "counts": {c: n for c in DIFF_CLASSES if (n := sum(1 for r in on if r["class"] == c))}}
        if rasterize:
            raster = etch_svg_raster.rasterize(path, path.with_suffix(".png"), long_edge)
            if raster.get("backend"):
                rec["png"] = str(path.with_suffix(".png"))
            else:
                rec["png"] = None; notes.append(f"{layer}: no PNG ({raster['reason']})")
        layer_recs.append(rec); svgs.append((layer, svg))
    public = [{k: v for k, v in r.items() if not k.startswith("_")} for r in changes]
    summary = _summary(counts, max_disp)
    rows_file = outdir / "diff.json"
    rows_file.write_text(json.dumps({"schema": DIFF_SCHEMA, "version": VERSION, "units": "mm", "counts": counts,
                                     "rows": public}, indent=1) + "\n", encoding="utf-8")
    value = {"schema": DIFF_SCHEMA, "version": VERSION, "units": "mm", "summary": summary, "counts": counts,
             "max_displacement_mm": max_disp, "max_move_mm": round(max_move / NM, 4),
             "region_mm": [round(c / NM, 4) for c in view],
             "mm_per_px": round(max(view[2] - view[0], view[3] - view[1]) / long_edge / NM, 6),
             "pixel_map": "px = (x_mm - region_mm[0]) / mm_per_px; py = (region_mm[3] - y_mm) / mm_per_px",
             "colours": dict(DIFF_COLOURS, unchanged=f"layer colour, opacity {DIM_OPACITY}"),
             "layers": layer_recs, "rows_file": str(rows_file), "html": None,
             "changes": public[:MAX_REPLY_CHANGES], "changes_total": len(public), "_svgs": svgs, "_kinds": kinds}
    if len(public) > MAX_REPLY_CHANGES:
        notes.append(f"changes: first {MAX_REPLY_CHANGES} of {len(public)} in the reply; all in rows_file")
    if notes:
        value["notes"] = notes
    return value


def diff_files(before: str, after: str, context: Iterable[str] = (), *, out_dir: str, region: str | None = None,
               layer: Iterable[str] = (), margin: str | None = None, max_move: str | None = None, html: bool = False,
               rasterize: bool = True) -> dict[str, Any]:
    """`etch copper preview --diff BEFORE AFTER` and etch_copper_preview(diff=[BEFORE, AFTER]); lengths carry units."""
    context = [context] if isinstance(context, str) else list(context or [])
    layer = [layer] if isinstance(layer, str) else list(layer or [])
    if not out_dir:
        raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "--out DIR is required (SVG and HTML files go there)")
    box = tuple(parse_length_list(region, "region", 4)) if region is not None else None
    pad = parse_length(margin, "margin") if margin is not None else DEFAULT_MARGIN_NM
    move = parse_length(max_move, "max_move") if max_move is not None else DEFAULT_MAX_MOVE_NM
    (bv, bh), (av, ah) = _load(before, "--diff BEFORE"), _load(after, "--diff AFTER")
    ctx = [_load(p, "context") for p in context]
    value = diff(bv, av, [v for v, _ in ctx], out_dir=out_dir, region=box, layers=layer, margin=pad, max_move=move,
                 html=html, rasterize=rasterize)
    kinds, svgs = value.pop("_kinds"), value.pop("_svgs")
    value["inputs"] = {"before": {"path": before, "sha256": bh, "kind": kinds["before"]},
                       "after": {"path": after, "sha256": ah, "kind": kinds["after"]},
                       "context": [{"path": p, "sha256": h} for p, (_, h) in zip(context, ctx)]}
    if html:
        rows = json.loads(Path(value["rows_file"]).read_text(encoding="utf-8"))["rows"]
        page = Path(out_dir) / "diff.html"
        page.write_text(_html(value["summary"], svgs, rows, value["inputs"]), encoding="utf-8")
        value["html"] = str(page)
    return value


def run(copper: Iterable[str] = (), context: Iterable[str] = (), *, out_dir: str, diff: Iterable[str] | None = None,
        html: bool = False, max_move: str | None = None, check: str | None = None, region: str | None = None,
        focus_net: Iterable[str] = (), focus_violations: bool = False, layer: Iterable[str] = (),
        margin: str | None = None, rasterize: bool = True) -> dict[str, Any]:
    """The one route of `etch copper preview` and etch_copper_preview: a render, or with ``diff`` a diff render."""
    copper = [copper] if isinstance(copper, str) else list(copper or [])
    if diff:
        diff = list(diff)
        if len(diff) != 2:
            raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "--diff takes exactly two files: BEFORE AFTER")
        if copper:
            raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "--diff BEFORE AFTER replaces the COPPER files; "
                                     "pass one or the other")
        if check or focus_violations or list(focus_net or []):
            raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "--check / --focus-net / --focus-violations "
                                     "do not apply to --diff (use --region and --layer)")
        return diff_files(diff[0], diff[1], context, out_dir=out_dir, region=region, layer=layer, margin=margin,
                          max_move=max_move, html=html, rasterize=rasterize)
    if html or max_move is not None:
        raise CopperPreviewError("COPPER_PREVIEW_INPUT_INVALID", "--html / --max-move need --diff BEFORE AFTER")
    return preview_files(copper, context, out_dir=out_dir, check=check, region=region, focus_net=focus_net,
                         focus_violations=focus_violations, layer=layer, margin=margin, rasterize=rasterize)
