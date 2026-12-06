"""Large PcbDoc 2D renders as native tiles at one zoom, stitched (etch_render_tiles)."""
import math
from pathlib import Path

import pytest

from etch_for_altium import etch_render_tiles as tiles

PIL = pytest.importorskip("PIL.Image")


def test_plan_covers_the_image_with_overlapping_tiles():
    rects = tiles.plan_tiles(2867, 4096, 1052, 1363)
    assert {r[2] for r in rects} == {1051} and {r[3] for r in rects} == {1362}   # parity of the image
    xs, ys = sorted({r[0] for r in rects}), sorted({r[1] for r in rects})
    assert xs[0] == 0 and xs[-1] + 1051 == 2867 and ys[0] == 0 and ys[-1] + 1362 == 4096
    assert all(b - a <= 1051 - tiles.OVERLAP_PX for a, b in zip(xs, xs[1:]))
    assert tiles.plan_tiles(800, 600, 1052, 1363) == [(0, 0, 800, 600)]


def _world(token: dict) -> tuple[object, dict]:
    """A fake native renderer: zoom = px per mm; colour from the global pixel index, so tiles agree exactly."""
    from PIL import Image
    ppm, w, h = token["zoom"], token["width"], token["height"]
    cx, cy = token["look_at"][0] / tiles.COORDS_PER_MM, token["look_at"][1] / tiles.COORDS_PER_MM
    image = Image.new("RGB", (w, h))
    pixels = image.load()
    for j in range(h):
        for i in range(w):
            gx, gy = math.floor(cx * ppm + i - w / 2 + 1e-6), math.floor(-cy * ppm + j - h / 2 + 1e-6)
            pixels[i, j] = (gx % 251, gy % 241, (gx * 7 + gy * 3) % 239)
    mapping = {"mm_to_px": [[ppm, 0, w / 2 - cx * ppm], [0, -ppm, h / 2 + cy * ppm]], "px_per_mm": ppm}
    return image, mapping


def _fake(tmp_path: Path, shift_tile: int | None = None):
    store = tmp_path / "host"
    store.mkdir()
    calls = []

    def call(params):
        calls.append(params)
        token = params.get("camera") or {"look_at": [12.6 * tiles.COORDS_PER_MM, 40.2 * tiles.COORDS_PER_MM, 0], "zoom": 2.0,
                                         "quaternion": [0, 0, 0, 1], "width": params["width"], "height": params["height"]}
        token = dict(token, width=params["width"], height=params["height"])
        if shift_tile is not None and len(calls) - 1 == shift_tile:
            token = dict(token, look_at=[token["look_at"][0] + 3 * tiles.COORDS_PER_MM / token["zoom"], *token["look_at"][1:]])
        image, mapping = _world(token)
        path = store / f"cap{len(calls)}.png"
        image.save(path)
        return {"result": {"captures": [{"path": str(path), "camera": dict(token, schema="org.etch.pcb-camera", view="2d"), "pixel_mapping": mapping}]}}

    def download(captures, prefix):
        source = Path(captures[0]["path"])
        target = tmp_path / f"{prefix}.png"
        target.write_bytes(source.read_bytes())
        return [{"file": target.name}]
    return call, download, calls


def test_tiles_stitch_pixel_identical_to_one_native_render(tmp_path):
    call, download, calls = _fake(tmp_path)
    clamp, full = (120, 90), (300, 225)
    first = call({"path": "b.PcbDoc", "pcb_region_nm": [0, 0, 1, 1], "width": clamp[0], "height": clamp[1]})["result"]
    result = tiles.render_tiled(call, download, {"path": "b.PcbDoc", "pcb_region_nm": [0, 0, 1, 1]}, first, full, clamp,
                                tmp_path, tmp_path / "out.png")
    assert result["overlap_identical"] and result["overlap_px_compared"] > 0 and result["tiles"] == len(calls) - 1 > 1
    assert all("pcb_region_nm" not in params for params in calls[1:])
    # The same camera at the full zoom in ONE (hypothetical, unclamped) render gives the same pixels.
    single, _ = _world(dict(first["captures"][0]["camera"], zoom=2.0 * full[0] / clamp[0], width=full[0], height=full[1]))
    from PIL import Image, ImageChops
    with Image.open(tmp_path / "out.png") as stitched:
        assert ImageChops.difference(stitched.convert("RGB"), single).getbbox() is None
    assert result["pixel_mapping"]["px_per_mm"] == pytest.approx(5.0)


def test_a_tile_off_its_plan_is_refused(tmp_path):
    call, download, _ = _fake(tmp_path, shift_tile=2)
    first = call({"path": "b.PcbDoc", "width": 120, "height": 90})["result"]
    with pytest.raises(ValueError, match="planned place|overlap pixels"):
        tiles.render_tiled(call, download, {"path": "b.PcbDoc"}, first, (300, 225), (120, 90), tmp_path, tmp_path / "out.png")


def test_untileable_results():
    assert not tiles.tileable({"captures": [{"camera": None, "pixel_mapping": {}}]})
    assert not tiles.tileable({"captures": [{"camera": {}, "pixel_mapping": {"error": "x"}}]})



def test_first_tile_adopts_altiums_zoom_precision():
    """Live 26.12: a zoom of 5.101649443845735e-05 reads back as 5.1016492713551004e-05; the tiles take Altium's value."""
    from etch_for_altium.etch_render_tiles import adopted_zoom

    class Mismatch(Exception):
        def __init__(self, payload):
            self.payload = payload
    requested = {"look_at": [15748032, 9842520, -16499.457], "quaternion": [0, 0, 0, 1], "zoom": 5.101649443845735e-05}
    actual = dict(requested, zoom=5.1016492713551004e-05)
    error = Mismatch({"error": {"code": "RENDER_CAMERA_READBACK_MISMATCH", "details": {"requested": requested, "actual": actual}}})
    assert adopted_zoom(error, requested) == 5.1016492713551004e-05
    sent = dict(requested, look_at=[15748032.4, 9842520.2, -16499.457])  # the host echoes its single-precision parse
    assert adopted_zoom(error, sent) == 5.1016492713551004e-05
    moved = Mismatch({"error": {"code": "RENDER_CAMERA_READBACK_MISMATCH", "details": {"requested": requested, "actual": dict(actual, look_at=[0, 0, 0])}}})
    assert adopted_zoom(moved, requested) is None
    assert adopted_zoom(Mismatch({"error": {"code": "OTHER"}}), requested) is None
    assert adopted_zoom(ValueError("x"), requested) is None


def test_overlap_tolerance_reports_and_refuses(tmp_path):
    from PIL import Image
    from etch_for_altium import etch_render_tiles as tiles
    a, b = Image.new("RGB", (100, 10), "white"), Image.new("RGB", (100, 10), "white")
    b.putpixel((10, 5), (0, 0, 0))
    a.save(tmp_path / "a.png"); b.save(tmp_path / "b.png")
    evidence = tiles.stitch([((0, 0, 100, 10), tmp_path / "a.png"), ((50, 0, 100, 10), tmp_path / "b.png")], (150, 10), tmp_path / "s.png")
    assert evidence["overlap_px_compared"] == 500 and evidence["overlap_px_differing"] == 1 and evidence["overlap_max_delta"] == 255
    assert not evidence["overlap_identical"] and not evidence["overlap_within_tolerance"]
