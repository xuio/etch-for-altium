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
py = (region[3] - y_mm) / mm_per_px (board y up, image y down)."""
from __future__ import annotations

import hashlib
import json
import re
from html import escape
from pathlib import Path
from typing import Any, Iterable

from . import copper_check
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
    prims: list[dict[str, Any]] = []
    for net, members in sorted(by_net.items()):
        for k, m in enumerate(members):
            kind = m.get("kind")
            if kind == "track":
                pts = [tuple(m["start_nm"]), tuple(m["end_nm"])]
            elif kind == "arc":
                pts = [tuple(p) for p in copper_check._arc_points(m)]
            elif kind == "via":
                at = tuple(m["at_nm"])
                span = copper_check._span(layers, m.get("start_layer"), m.get("stop_layer"))
                prims.append({"kind": "via", "id": f"{net}:via@{at[0] / NM:.3f},{at[1] / NM:.3f}", "net": net,
                              "layer": "Multi-Layer", "layers": span, "at": at, "r": m["diameter_nm"] / 2,
                              "hole": m["hole_diameter_nm"] / 2})
                continue
            else:
                continue
            r = m["width_nm"] / 2
            prims.append({"kind": kind, "id": f"{net}:{kind}#{k}", "net": net, "layer": m["layer"], "pts": pts, "r": r})
    for ref, p in sorted(ctx["pads"].items()):
        prims.append({"kind": "pad", "id": ref, "net": p["net"], "layer": p["layer"], "core": p["core"], "r": p["r"],
                      "name": ref.rsplit(".", 1)[-1], "size": p["size"]})
    for p in prims:
        p["bbox"] = _bbox(p)
    return {"layers": layers, "prims": prims, "nets": sorted({p["net"] for p in prims if p["net"]})}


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


def render_svg(scene: dict[str, Any], view: tuple[float, float, float, float], violations: list[dict[str, Any]],
               *, layers: list[str] | None = None, long_edge: int = CROP_PX) -> str:
    """SVG of ``view`` (nm, x0 y0 x1 y1); strokes for grid/markers sized in pixels of a ``long_edge`` image."""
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
