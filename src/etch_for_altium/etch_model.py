"""`etch model`: LLM-in-the-loop 3D model placement for vendor STEP bodies (2026-09-27).

The loop: ``inspect`` the footprint (pads, courtyard, bodies, current transform) -> ``preview`` candidate
transforms (``--coarse`` renders all 24 axis-aligned orientations as a contact sheet; ``--set`` refines
one field at a time) -> look at Altium's own renders -> ``apply`` the chosen preview id. The host only
applies a transform that was previewed on the exact source bytes; the applied library is written back
over the local file. Renders and receipts stay under ``<state>/model/<footprint>/<stamp>/`` as the
human audit trail. The retired M11-M13 solver is not used.
"""
from __future__ import annotations

import copy
import json
from datetime import datetime
from pathlib import Path, PureWindowsPath
from typing import Any, Callable

from . import etch_daily
from .managed_bridge import ManagedBridge

PREVIEW_ROOT = r"C:\Etch\canaries\model-preview"   # default instance; named instances: preview_root()
INTERNAL_PER_MM = 10000 / 0.0254              # Altium internal units: 10000 per mil
# The 24 axis-aligned orientations: which model axis points up (rx, ry) x yaw (rz). Altium renders
# them, so no rotation convention is assumed here.
UP_AXES = {"rx0": (0, 0), "rx180": (180, 0), "rx90": (90, 0), "rxm90": (-90, 0), "ry90": (0, 90), "rym90": (0, -90)}
YAWS = (0, 90, 180, 270)
COARSE_VIEWS = ("front", "top")
Log = Callable[[str], None]


def coarse_transforms(current: dict) -> list[dict]:
    rows = []
    for name, (rx, ry) in UP_AXES.items():
        for rz in YAWS:
            transform = copy.deepcopy(current)
            transform["model_rotation_deg"] = [rx, ry, rz]
            rows.append({"id": f"{name}_rz{rz}", "transform": transform})
    return rows


def with_fields(current: dict, fields: dict) -> dict:
    """``current`` with mm/degree fields replaced; internal units follow the mm values."""
    allowed = {"origin_mm", "rotation_deg", "model_rotation_deg", "model_dz_mm", "standoff_height_mm"}
    unknown = set(fields) - allowed
    if unknown:
        raise ValueError(f"unknown transform field(s) {sorted(unknown)}; use {sorted(allowed)}")
    transform = copy.deepcopy(current)
    transform.update(fields)
    transform["origin_internal"] = [round(value * INTERNAL_PER_MM) for value in transform["origin_mm"]]
    transform["model_dz_internal"] = round(transform["model_dz_mm"] * INTERNAL_PER_MM)
    transform["standoff_height_internal"] = round(transform["standoff_height_mm"] * INTERNAL_PER_MM)
    return transform


def preview_root(settings: Any) -> str:
    """Host folder for preview renders: the shared canary root on the default instance, else
    ``<host_work_root>\\canaries\\model-preview`` (a named instance only allows its own work root).
    No settings (a stager without them) keeps the shared canary root."""
    if settings is None:
        return PREVIEW_ROOT
    root = str(settings.host_work_root).rstrip("\\/")
    if root.lower() == etch_daily.DEFAULT_HOST_WORK_ROOT.lower():
        return PREVIEW_ROOT
    return rf"{root}\canaries\model-preview"


def _stage(bridge: ManagedBridge, library: Path) -> tuple[etch_daily.Stager, Any]:
    settings = etch_daily.load_settings()
    stager = etch_daily.Stager(bridge, settings, log=lambda message: None)
    return stager, stager.push_library(library, etch_daily.slot_path(settings, library))


def inspect(bridge: ManagedBridge, library: Path, footprint: str, staged: Any = None) -> dict:
    if staged is None:
        _, staged = _stage(bridge, library)
    result = bridge.call("library.model_transform.inspect", {"path": staged.native, "components": [footprint], "include_pads": True})
    component = (result.get("components") or [{}])[0]
    pads = component.get("pads") or []
    return {
        "footprint": footprint, "library": str(library),
        "pad_count": len(pads),
        "pads": [{key: pad.get(key) for key in ("designator", "center_mm", "size_mm", "hole_size_mm")} for pad in pads],
        "courtyard_bounds_mm": component.get("courtyard_bounds_mm"),
        "assembly_bounds_mm": component.get("assembly_bounds_mm"),
        "bodies": [{key: model.get(key) for key in ("body_unique_id", "model_file_name", "body_bounds_mm", "overall_height_mm", "transform")}
                   for model in component.get("models") or []],
    }


def preview(bridge: ManagedBridge, library: Path, footprint: str, state_dir: Path, log: Log, *,
            coarse: bool = False, candidates: list[dict] | None = None, body: str | None = None,
            views: list[str] | None = None, seat: str | None = None, freeze_screen: bool = True,
            zooms: list[dict] | None = None, grid_mm: float | None = None) -> dict:
    """Render candidates on a host copy; download captures (and a contact sheet) to the state dir."""
    stager, staged = _stage(bridge, library)
    # Same staged bytes: the host reuses this inspect for the preview's own copy of the library.
    footprint_info = inspect(bridge, library, footprint, staged)
    current = next(row for row in footprint_info["bodies"] if body is None or row["body_unique_id"] == body)["transform"]
    grids = {"*": grid_mm} if grid_mm else {}
    grids.update({zoom["name"]: zoom["grid_mm"] for zoom in zooms or [] if zoom.get("grid_mm")})
    zooms = [_resolve_zoom(zoom, footprint_info["pads"]) for zoom in zooms or []]
    rows = coarse_transforms(current) if coarse else []
    rows += [{"id": row["id"], "transform": with_fields(current, row["fields"])} for row in candidates or []]
    if not rows:
        raise ValueError("nothing to preview: pass --coarse and/or --set")
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S-%f")     # unique per call: agents may preview concurrently
    out_root = preview_root(getattr(stager, "settings", None))
    params: dict[str, Any] = {"path": staged.native, "expected_sha256": staged.sha256, "component": footprint,
                              "transforms": rows, "output_directory": rf"{out_root}\{stamp}"}
    if body:
        params["body_unique_id"] = body
    if views or coarse:
        params["views"] = list(views or COARSE_VIEWS)
    params["seat"] = seat or ("center-bottom" if coarse else "none")
    params["freeze_screen"] = freeze_screen
    if zooms:
        params["zooms"] = zooms
    log(f"previewing {len(rows)} transform(s) of {footprint}")
    receipt = bridge.call("library.model_transform.preview", params)
    local = state_dir / "model" / footprint / stamp
    local.mkdir(parents=True, exist_ok=True)
    downloads = []
    for row in receipt["previews"]:
        for capture in row["captures"]:
            destination = local / f"{row['id']}-{capture['view']}{'-' + capture['zoom'] if capture.get('zoom') else ''}.png"
            downloads.append((capture["path"], capture["sha256"], destination))
            capture["local_path"] = str(destination)
    etch_daily.download_all(bridge, downloads)   # concurrent, each hash-verified
    (local / "preview-receipt.json").write_text(json.dumps(receipt, indent=2), encoding="utf-8")
    overlays = {row["id"]: annotate(receipt, row, local, grids) for row in receipt["previews"] if row["captures"]}
    sheets = contact_sheets(receipt, local) if sum(1 for row in receipt["previews"] if row["captures"]) > 1 else []
    return {"footprint": footprint, "receipt": receipt["receipt_path"], "local": str(local), "contact_sheets": sheets,
            "current_transform": receipt["current_transform"], "pads_bounds_mm": receipt["pads_bounds_mm"],
            "courtyard_bounds_mm": receipt["courtyard_bounds_mm"],
            "previews": [{"id": row["id"], "model_rotation_deg": row["transform"]["model_rotation_deg"],
                          "origin_mm": row["transform"]["origin_mm"], "model_dz_mm": row["transform"]["model_dz_mm"],
                          "standoff_height_mm": row["transform"]["standoff_height_mm"],
                          "measurements": row["measurements"], "seat": row.get("seat"),
                          "captures": {capture["view"] + (":" + capture["zoom"] if capture.get("zoom") else ""): capture["local_path"]
                                       for capture in row["captures"]},
                          "rendered": bool(row["captures"]), "annotated": overlays.get(row["id"], {})}
                         for row in receipt["previews"]]}


def _resolve_zoom(zoom: dict, pads: list[dict]) -> dict:
    """A zoom centred on a pad (``{"pad": "A1"}``) becomes a centre in the view's axes: plan views
    x,y of the pad; front x at board level; right y at board level."""
    if "pad" not in zoom:
        return {key: zoom[key] for key in ("name", "view", "center_mm", "span_mm")}
    pad = next((row for row in pads if str(row.get("designator")) == str(zoom["pad"])), None)
    if pad is None:
        raise ValueError(f"zoom {zoom['name']}: no pad {zoom['pad']!r} in the footprint")
    x, y = pad["center_mm"]
    center = {"top": [x, y], "bottom": [x, y], "front": [x, 0.0], "right": [y, 0.0]}[zoom["view"]]
    return {"name": zoom["name"], "view": zoom["view"], "center_mm": center, "span_mm": zoom["span_mm"]}


def contact_sheets(receipt: dict, local: Path) -> list[str]:
    """One labelled grid image for all candidates: per tile the captured views stacked (front above
    top for --coarse), with id, top height and body-vs-pad offset, so a pass needs one look."""
    from PIL import Image, ImageDraw
    shown = [row for row in receipt["previews"] if row["captures"]]
    views = [view for view in ("front", "top", "right", "2d", "bottom")
             if any(capture["view"] == view for row in shown for capture in row["captures"])]
    tile_w, view_h, label_h = 300, 170, 30
    columns = 4 if len(shown) > 6 else len(shown)
    rows = (len(shown) + columns - 1) // columns
    tile_h = label_h + view_h * len(views)
    sheet = Image.new("RGB", (columns * tile_w, rows * tile_h), "white")
    draw = ImageDraw.Draw(sheet)
    for index, row in enumerate(shown):
        x, y = (index % columns) * tile_w, (index // columns) * tile_h
        measurements = row.get("measurements") or {}
        delta = measurements.get("body_center_minus_pad_center_mm") or ["?", "?"]
        draw.text((x + 5, y + 3), row["id"], fill="black")
        draw.text((x + 5, y + 15), f"h {round(measurements.get('overall_height_mm') or 0, 2)}  d {delta[0]},{delta[1]}", fill="#555555")
        for slot, view in enumerate(views):
            capture = next((c for c in row["captures"] if c["view"] == view and not c.get("zoom")), None)
            if capture is None:
                continue
            image = Image.open(capture["local_path"]).convert("RGB")
            image.thumbnail((tile_w - 6, view_h - 4))
            sheet.paste(image, (x + (tile_w - image.width) // 2, y + label_h + slot * view_h + (view_h - image.height) // 2))
        draw.rectangle([x, y, x + tile_w - 1, y + tile_h - 1], outline="#bbbbbb")
    path = local / "contact.png"
    sheet.save(path)
    return [str(path)]


def apply(bridge: ManagedBridge, library: Path, picks: list[dict]) -> dict:
    """Apply previewed transforms (one per footprint) in one guarded write, then write the library back.

    ``picks``: ``[{"receipt": <local or host preview receipt>, "id": <preview id>}, ...]``; every receipt must
    come from a preview of the current library bytes.
    """
    stager, staged = _stage(bridge, library)
    items = []
    for pick in picks:
        receipt = str(pick["receipt"])
        if not PureWindowsPath(receipt).drive:                # a local receipt copy: use the host original
            receipt = json.loads(Path(receipt).read_text(encoding="utf-8"))["receipt_path"]
        items.append({"preview_receipt_path": receipt, "preview_id": pick["id"]})
    result = bridge.call("library.model_transform.apply", {"path": staged.native, "expected_sha256": staged.sha256, "items": items})
    status = result.get("status", "applied")
    if status == "unchanged":
        # Repeat apply: every body already held its previewed transform and the host saved nothing, so there is
        # nothing to download; the local library keeps its bytes (no rewrite, no new mtime).
        if not (result["native_sha256_before"] == result["native_sha256_after"] == staged.sha256):
            raise etch_daily.SlotConflict(
                f"host reported 'unchanged' but its library hash moved ({result['native_sha256_before']} -> "
                f"{result['native_sha256_after']}, staged {staged.sha256}); pull before applying again")
        written = {"path": str(staged.local), "sha256": staged.sha256, "unchanged": True}
    else:
        written = stager.write_back(staged, result["native_sha256_after"])
    return {"status": status,
            "changes": [{"footprint": row["component"], "preview_id": row["preview_id"], "before": row["before_transform"],
                         "after": row["after_transform"]} for row in result["changes"]],
            "receipt": result["receipt_path"], "local": written}

def _mapping(receipt: dict, capture: dict) -> Callable[[float, float, float], tuple[float, float]] | None:
    """Footprint (x, y, height) mm -> image pixel, from the capture's own camera (orthographic).

    top/2d share Altium's exact 2D frame; front looks along +Y (screen right +X, up = height); right
    has +Y up and height growing to the left. Altium's 3D z is negative upwards.
    """
    camera = capture.get("camera") or {}
    origin = receipt.get("board_origin_internal")
    if not camera.get("look_at") or not camera.get("zoom") or not origin or camera.get("is_perspective"):
        return None
    look_x, look_y, look_z = camera["look_at"]
    look_h = -look_z
    zoom, width, height, view = camera["zoom"], capture["width"], capture["height"], capture["view"]

    def to_pixel(x_mm: float, y_mm: float, h_mm: float = 0.0) -> tuple[float, float]:
        x = origin[0] + x_mm * INTERNAL_PER_MM - look_x
        y = origin[1] + y_mm * INTERNAL_PER_MM - look_y
        h = h_mm * INTERNAL_PER_MM - look_h
        if view in ("top", "2d"):
            return width / 2 + x * zoom, height / 2 - y * zoom
        if view == "front":
            return width / 2 + x * zoom, height / 2 - h * zoom
        if view == "right":
            return width / 2 - h * zoom, height / 2 - y * zoom
        if view == "bottom":                            # seen from below: mirrored in x
            return width / 2 - x * zoom, height / 2 - y * zoom
        raise ValueError(view)
    return to_pixel


# Which footprint axes each view shows: (screen-horizontal axis, screen-vertical axis).
_VIEW_AXES = {"top": ("x", "y"), "2d": ("x", "y"), "bottom": ("x", "y"), "front": ("x", "h"), "right": ("h", "y")}
_GRID_STEPS = (0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1.0, 2.0)


def annotate(receipt: dict, row: dict, local: Path, grids: dict | None = None) -> dict:
    """Registered overlays on every capture: mm grid on the two visible axes, board line (height 0) on
    side views, pad-field and body centres and pad 1 on plan views, offsets in mm; plus zoomed crops
    of both ends of the pad field from the top view."""
    from PIL import Image, ImageDraw
    pads = receipt.get("pads") or []
    bounds = receipt.get("pads_bounds_mm")
    measurements = row.get("measurements") or {}
    body = measurements.get("body_bounds_mm")
    out: dict[str, Any] = {}
    for capture in row["captures"]:
        to_pixel = _mapping(receipt, capture)
        view = capture["view"]
        if to_pixel is None or not bounds or view not in _VIEW_AXES:
            continue
        horizontal, vertical = _VIEW_AXES[view]

        def point(axis_values: dict) -> tuple[float, float]:
            return to_pixel(axis_values.get("x", 0.0), axis_values.get("y", 0.0), axis_values.get("h", 0.0))

        image = Image.open(capture["local_path"]).convert("RGB")
        draw = ImageDraw.Draw(image, "RGBA")
        per_mm = abs(point({horizontal: 1})[0] - point({horizontal: 0})[0])
        # grids: {"*": mm, "<zoom name>": mm} explicit steps; otherwise finer automatically as the view zooms in
        explicit = (grids or {}).get(capture.get("zoom") or "", (grids or {}).get("*"))
        step = explicit or next((value for value in _GRID_STEPS if value * per_mm >= 18), _GRID_STEPS[-1])
        for index in range(-2000, 2001):
            value = round(index * step, 4)
            major = index % 5 == 0
            color = (0, 170, 255, 120) if major else (0, 170, 255, 45)
            px = point({horizontal: value})[0]
            py = point({vertical: value})[1]
            if 0 <= px <= image.width:
                draw.line([(px, 0), (px, image.height)], fill=color, width=1)
                if major:
                    draw.text((px + 2, 2), f"{horizontal}={value:g}", fill=(0, 120, 200, 255))
            if 0 <= py <= image.height:
                draw.line([(0, py), (image.width, py)], fill=color, width=1)
                if major:
                    draw.text((2, py + 2), f"{vertical}={value:g}", fill=(0, 120, 200, 255))
        if "h" in (horizontal, vertical):                     # board surface
            if horizontal == "h":
                bx = point({"h": 0})[0]
                draw.line([(bx, 0), (bx, image.height)], fill=(230, 60, 0, 255), width=2)
            else:
                by = point({"h": 0})[1]
                draw.line([(0, by), (image.width, by)], fill=(230, 60, 0, 255), width=2)
        else:
            center = {"x": (bounds[0] + bounds[2]) / 2, "y": (bounds[1] + bounds[3]) / 2}
            cx, cy = point(center)
            draw.line([(cx - 25, cy), (cx + 25, cy)], fill=(0, 200, 0, 255), width=2)
            draw.line([(cx, cy - 25), (cx, cy + 25)], fill=(0, 200, 0, 255), width=2)
            if body:
                ax, ay = point({"x": body[0], "y": body[3]})
                cx1, cy1 = point({"x": body[2], "y": body[1]})
                bx0, bx1, by0, by1 = min(ax, cx1), max(ax, cx1), min(ay, cy1), max(ay, cy1)     # bottom view is mirrored
                draw.rectangle([bx0, by0, bx1, by1], outline=(255, 0, 255, 255), width=2)
                mx, my = (bx0 + bx1) / 2, (by0 + by1) / 2
                draw.line([(mx - 18, my - 18), (mx + 18, my + 18)], fill=(255, 0, 255, 255), width=2)
                draw.line([(mx - 18, my + 18), (mx + 18, my - 18)], fill=(255, 0, 255, 255), width=2)
            first = next((pad for pad in pads if pad.get("designator") in ("1", "A1")), None)
            if first:
                px, py = point({"x": first["center_mm"][0], "y": first["center_mm"][1]})
                draw.ellipse([px - 14, py - 14, px + 14, py + 14], outline=(255, 140, 0, 255), width=3)
        delta = measurements.get("body_center_minus_pad_center_mm") or ["?", "?"]
        legend = (f"{view}{' zoom ' + capture['zoom'] if capture.get('zoom') else ''}: grid {step:g} mm ({horizontal} across, {vertical} up/down)  |  red: board surface  |  green +: pad-field "
                  f"centre  |  magenta: body  |  orange: pad 1  |  body - pads = ({delta[0]}, {delta[1]}) mm  |  "
                  f"top height {round(measurements.get('overall_height_mm') or 0, 3)} mm")
        draw.rectangle([0, image.height - 22, image.width, image.height], fill=(255, 255, 255, 220))
        draw.text((6, image.height - 18), legend, fill=(0, 0, 0, 255))
        zoom = capture.get("zoom")
        path = local / f"{row['id']}-{view}{'-' + zoom if zoom else ''}-grid.png"
        image.save(path)
        out[view + (":" + zoom if zoom else "")] = str(path)
        if view == "top" and not zoom:
            out["top_ends"] = _end_crops(Image.open(path), lambda x, y: to_pixel(x, y, 0.0), bounds, local / f"{row['id']}-top")
    return out


def _end_crops(image: Any, to_pixel: Callable[[float, float], tuple[float, float]], bounds: list[float], stem: Path) -> list[str]:
    """Zoomed crops of both ends of the pad field along its long axis (where misalignment shows)."""
    horizontal = bounds[2] - bounds[0] >= bounds[3] - bounds[1]
    half = 1.5
    ends = ([(bounds[0], (bounds[1] + bounds[3]) / 2), (bounds[2], (bounds[1] + bounds[3]) / 2)] if horizontal
            else [((bounds[0] + bounds[2]) / 2, bounds[1]), ((bounds[0] + bounds[2]) / 2, bounds[3])])
    paths = []
    for number, (x, y) in enumerate(ends, 1):
        left, top = to_pixel(x - half, y + half)
        right, bottom = to_pixel(x + half, y - half)
        box = [max(0, int(left)), max(0, int(top)), min(image.width, int(right)), min(image.height, int(bottom))]
        if box[2] - box[0] < 8 or box[3] - box[1] < 8:
            continue
        crop = image.crop(box)
        crop = crop.resize((crop.width * 4, crop.height * 4))
        path = Path(f"{stem}-end{number}.png")
        crop.save(path)
        paths.append(str(path))
    return paths
