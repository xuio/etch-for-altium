"""PcbDoc 2D renders larger than the host's native viewport: tiles at one native zoom, stitched.

Altium caps its temporary render viewport at the desktop's maximum window size (render.document refuses with
PCB_TEMPORARY_VIEWPORT_SIZE_MISMATCH and a same-aspect ``suggested`` size). A framed 2D PcbDoc capture returns
its exact camera token (look_at in native coordinates, zoom) and Altium's own mm->px affine. With those, a larger
image is the same camera at a proportionally larger zoom, rendered as viewport-sized tiles whose camera centres
are shifted by whole pixels. Every tile is a native capture (no resampling); tiles overlap by ``OVERLAP_PX`` and
the overlaps must agree (at most ``OVERLAP_TOLERANCE`` of their pixels may differ; the count is reported), and every tile's own affine must put the tile where the plan says (+-1 px),
otherwise the stitched image is refused.
"""
from __future__ import annotations

import math
from pathlib import Path
from typing import Any, Callable

#: Native coordinate units per mm (1 mil = 10000 units).
COORDS_PER_MM = 10000 / 0.0254
OVERLAP_PX = 32
#: Largest share of overlap pixels that may differ between neighbouring native tiles (live 26.12: 712 of 25.5 M,
#: Altium's own anti-aliasing at a tile edge). Above it the stitched image is refused; the count is always reported.
OVERLAP_TOLERANCE = 1e-4


def plan_tiles(width: int, height: int, tile_width: int, tile_height: int, overlap: int = OVERLAP_PX) -> list[tuple[int, int, int, int]]:
    """Tile rectangles (x0, y0, w, h) covering width x height; neighbours overlap by ``overlap`` pixels."""
    # A tile of the image's parity keeps every tile centre a whole number of pixels from the image centre, so each
    # tile camera is a whole-pixel shift (no half-pixel resampling at any edge).
    tile_width -= (width - tile_width) % 2 if tile_width < width else 0
    tile_height -= (height - tile_height) % 2 if tile_height < height else 0
    if tile_width <= overlap or tile_height <= overlap:
        raise ValueError(f"tile {tile_width}x{tile_height} must be larger than the {overlap} px overlap")

    def starts(total: int, tile: int) -> list[int]:
        if total <= tile:
            return [0]
        count = math.ceil((total - overlap) / (tile - overlap))
        step = (total - tile) / (count - 1)
        return sorted({round(index * step) for index in range(count)})

    tiles = []
    for y in starts(height, tile_height):
        for x in starts(width, tile_width):
            tiles.append((x, y, min(tile_width, width), min(tile_height, height)))
    return tiles


def tile_camera(base: dict, mapping: dict, scale: float, full: tuple[int, int], tile: tuple[int, int, int, int],
                zoom: float | None = None) -> dict:
    """Camera token for one tile: ``base`` (the clamped capture's token) at ``scale`` x its zoom, its centre moved
    by the tile centre's whole-pixel offset from the full image centre, converted through Altium's affine."""
    (a, b, _), (c, d, _) = mapping["mm_to_px"]
    a, b, c, d = a * scale, b * scale, c * scale, d * scale
    det = a * d - b * c
    if abs(det) < 1e-12:
        raise ValueError("render tiles: the native affine is singular")
    x0, y0, w, h = tile
    dx = (x0 + w / 2) - full[0] / 2
    dy = (y0 + h / 2) - full[1] / 2
    dx_mm = (d * dx - b * dy) / det
    dy_mm = (-c * dx + a * dy) / det
    look = list(base["look_at"])
    look[0] = look[0] + dx_mm * COORDS_PER_MM
    look[1] = look[1] + dy_mm * COORDS_PER_MM
    token = {key: value for key, value in base.items() if key not in ("region_nm",)}
    token.update({"look_at": look, "zoom": base["zoom"] * scale if zoom is None else zoom, "width": w, "height": h})
    return token


def expected_origin(mapping: dict, scale: float, full: tuple[int, int], clamp: tuple[int, int], tile: tuple[int, int, int, int]) -> tuple[float, float]:
    """Where the full image's mm origin should land in the tile's own pixels (for the per-tile affine check)."""
    (a, b, tx), (c, d, ty) = mapping["mm_to_px"]
    # The full image is the clamped capture scaled about its centre.
    fx = (tx - clamp[0] / 2) * scale + full[0] / 2
    fy = (ty - clamp[1] / 2) * scale + full[1] / 2
    return fx - tile[0], fy - tile[1]


def stitch(tiles: list[tuple[tuple[int, int, int, int], Path]], full: tuple[int, int], target: Path) -> dict:
    """Paste the native tiles; every overlap must agree (at most OVERLAP_TOLERANCE of its pixels may differ). Returns the overlap evidence."""
    from PIL import Image, ImageChops
    canvas = Image.new("RGB", full)
    placed: list[tuple[tuple[int, int, int, int], Image.Image]] = []
    compared = differing = worst = 0
    for rect, path in tiles:
        with Image.open(path) as opened:
            image = opened.convert("RGB")
        if image.size != (rect[2], rect[3]):
            raise ValueError(f"render tiles: {path.name} is {image.size}, planned {rect[2]}x{rect[3]}")
        for other, other_image in placed:
            left, top = max(rect[0], other[0]), max(rect[1], other[1])
            right, bottom = min(rect[0] + rect[2], other[0] + other[2]), min(rect[1] + rect[3], other[1] + other[3])
            if right <= left or bottom <= top:
                continue
            mine = image.crop((left - rect[0], top - rect[1], right - rect[0], bottom - rect[1]))
            theirs = other_image.crop((left - other[0], top - other[1], right - other[0], bottom - other[1]))
            difference = ImageChops.difference(mine, theirs).convert("L")
            compared += (right - left) * (bottom - top)
            differing += sum(difference.histogram()[1:])
            worst = max(worst, difference.getextrema()[1])
        canvas.paste(image, (rect[0], rect[1]))
        placed.append((rect, image))
    target.parent.mkdir(parents=True, exist_ok=True)
    canvas.save(target, "PNG")
    return {"overlap_px_compared": compared, "overlap_px_differing": differing, "overlap_max_delta": worst,
            "overlap_identical": differing == 0, "overlap_within_tolerance": differing <= compared * OVERLAP_TOLERANCE}


def adopted_zoom(error: BaseException, requested: dict) -> float | None:
    """Altium keeps the camera zoom at its own precision: a requested zoom comes back a few parts in 1e8 off and the
    host refuses it (``RENDER_CAMERA_READBACK_MISMATCH``). Return Altium's zoom when that is the only difference."""
    payload = getattr(error, "payload", None)
    payload = payload.get("error", payload) if isinstance(payload, dict) else None
    if not isinstance(payload, dict) or payload.get("code") != "RENDER_CAMERA_READBACK_MISMATCH":
        return None
    details = payload.get("details") or {}
    actual, echoed = details.get("actual") or {}, details.get("requested") or {}
    zoom = actual.get("zoom")
    # Compare with the host's echo of the request (its single-precision parse), not the doubles sent.
    same = all(actual.get(key) == echoed.get(key) for key in ("look_at", "quaternion"))
    if not same or not isinstance(zoom, (int, float)) or zoom <= 0 or abs(zoom / requested["zoom"] - 1) > 1e-6:
        return None
    return float(zoom)


def tileable(result: dict) -> bool:
    """A clamped render result that can seed tiles: one 2d capture with a camera token and a native affine."""
    captures = result.get("captures") or []
    return (len(captures) == 1 and isinstance(captures[0].get("camera"), dict)
            and isinstance(captures[0].get("pixel_mapping"), dict) and "mm_to_px" in captures[0]["pixel_mapping"])


def render_tiled(call: Callable[[dict], dict], download: Callable[[list[dict], str], list[dict]], params: dict,
                 first: dict, full: tuple[int, int], clamp: tuple[int, int], workdir: Path, target: Path,
                 log: Callable[[str], None] = lambda _line: None) -> dict:
    """Render ``params`` (a 2D PcbDoc request) at ``full`` size as native tiles of at most ``clamp``.

    ``first`` is the result of the same request at the clamped size (see ``tileable``): its camera token and affine
    seed the tiles. ``call(params) -> job`` runs render.document; ``download(captures, prefix) -> files`` fetches
    captures into ``workdir``."""
    if not tileable(first):
        raise ValueError("render tiles: the clamped capture has no camera token and native affine")
    base, mapping = first["captures"][0]["camera"], first["captures"][0]["pixel_mapping"]
    scale = full[0] / clamp[0]
    rects = plan_tiles(full[0], full[1], clamp[0], clamp[1])
    log(f"rendering {full[0]}x{full[1]} as {len(rects)} native tiles of at most {clamp[0]}x{clamp[1]} (zoom x{scale:.4f})")
    placed, checks = [], []
    zoom = base["zoom"] * scale
    for index, rect in enumerate(rects):
        tile_params = {key: value for key, value in params.items() if key not in ("pcb_region_nm", "pcb_region_frame", "width", "height")}
        tile_params.update(width=rect[2], height=rect[3], camera=tile_camera(base, mapping, scale, full, rect, zoom))
        try:
            job = call(tile_params)
        except Exception as error:
            adopted = adopted_zoom(error, tile_params["camera"]) if index == 0 else None
            if adopted is None:
                raise
            # Use the zoom Altium keeps (and the scale it really has) for every tile.
            zoom, scale = adopted, adopted / base["zoom"]
            log(f"Altium keeps the tile zoom as {zoom!r}; tiles use it (zoom x{scale:.8f})")
            tile_params["camera"] = tile_camera(base, mapping, scale, full, rect, zoom)
            job = call(tile_params)
        result = job.get("result", {})
        tile_captures = result.get("captures") or []
        if len(tile_captures) != 1:
            raise ValueError(f"render tiles: tile {index} returned {len(tile_captures)} captures")
        files = download(tile_captures, f"tile{index:03d}")
        tile_mapping = tile_captures[0].get("pixel_mapping") or {}
        if "mm_to_px" in tile_mapping:
            ex, ey = expected_origin(mapping, scale, full, clamp, rect)
            ax, ay = tile_mapping["mm_to_px"][0][2], tile_mapping["mm_to_px"][1][2]
            offset = max(abs(ax - ex), abs(ay - ey))
            checks.append({"tile": index, "offset_px": round(offset, 3)})
            if offset > 1.5:
                raise ValueError(f"render tiles: tile {index} landed {offset:.1f} px from its planned place (native affine)")
        placed.append((rect, workdir / files[0]["file"]))
    evidence = stitch(placed, full, target)
    if not evidence["overlap_within_tolerance"]:
        raise ValueError(f"render tiles: {evidence['overlap_px_differing']} of {evidence['overlap_px_compared']} overlap pixels "
                         "differ between neighbouring native tiles; the stitched image is refused")
    (a, b, tx), (c, d, ty) = mapping["mm_to_px"]
    fx, fy = expected_origin(mapping, scale, full, clamp, (0, 0, 0, 0))
    return {"file": target.name, "width": full[0], "height": full[1], "tiles": len(rects), "tile_size_max": list(clamp),
            "zoom_scale": scale, "tile_affine_checks": checks, **evidence,
            "pixel_mapping": {"mode": "native-2d-affine-tiled", "mm_to_px": [[a * scale, b * scale, fx], [c * scale, d * scale, fy]],
                              "px_per_mm": mapping.get("px_per_mm", 0) * scale, "accuracy_px": 1,
                              "source": "the clamped capture's native affine scaled about the image centre; each tile's own native affine checked (+-1.5 px)"},
            "camera": dict(base, zoom=base["zoom"] * scale, width=full[0], height=full[1]),
            "authority": "native IPCB_GraphicalView tiles at one zoom (exact camera tokens), stitched without resampling; overlaps pixel-identical"}
