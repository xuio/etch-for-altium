"""Client-side SVG -> PNG for native-SVG schematic crops (etch_svg_raster + etch_render_doc._rasterize_svgs)."""
import builtins
import shutil
import sys
import struct
import subprocess
import zlib

import pytest

from etch_for_altium import etch_render_doc, etch_svg_raster

CROP = ('<?xml version="1.0"?>\n<svg width="35.56mm" height="55.88mm" viewBox="36480 -38400 8960 14080" '
        'preserveAspectRatio="none" version="1.1"><rect x="36480" y="-38400" width="8960" height="14080" fill="#FFFCF8"/></svg>')


def _png(width, height):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    raw = b"".join(b"\x00" + b"\xff\xff\xff" * width for _ in range(height))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


def test_pixel_size_follows_viewbox_aspect_long_edge():
    assert etch_svg_raster.pixel_size(CROP, 1600) == (1018, 1600)        # 8960 x 14080 portrait
    assert etch_svg_raster.pixel_size('<svg viewBox="0 0 200 100">', 1000) == (1000, 500)
    assert etch_svg_raster.pixel_size('<svg viewBox="0 0 200 100">', 99999) == (8192, 4096)


def test_pixel_size_refuses_missing_or_degenerate_viewbox():
    with pytest.raises(ValueError, match="viewBox"):
        etch_svg_raster.pixel_size('<svg width="10mm" height="5mm">')
    with pytest.raises(ValueError, match="degenerate"):
        etch_svg_raster.pixel_size('<svg viewBox="0 0 0 10">')


def test_pixel_sized_svg_rewrites_only_root_size():
    sized = etch_svg_raster.pixel_sized_svg(CROP, 1018, 1600)
    assert '<svg width="1018" height="1600" viewBox="36480 -38400 8960 14080"' in sized
    assert "mm" not in sized.split(">", 2)[1] and 'width="8960"' in sized   # child rect untouched


def test_no_backend_keeps_svg_and_reports_reason(tmp_path, monkeypatch):
    real_import = builtins.__import__
    monkeypatch.setattr(builtins, "__import__", lambda name, *a, **k: (_ for _ in ()).throw(ImportError(name))
                        if name == "resvg_py" else real_import(name, *a, **k))
    monkeypatch.setattr(shutil, "which", lambda _name: None)
    svg = tmp_path / "crop.svg"
    svg.write_text(CROP, encoding="utf-8")
    result = etch_svg_raster.rasterize(svg, tmp_path / "crop.png")
    assert result["backend"] is None and "resvg_py not importable" in result["reason"]
    assert svg.read_text(encoding="utf-8") == CROP and sorted(p.name for p in tmp_path.iterdir()) == ["crop.svg"]


def test_rasterize_svgs_adds_png_entry_and_lifts_mapping_check(tmp_path, monkeypatch):
    (tmp_path / "s--sch-region-u500.svg").write_text(CROP, encoding="utf-8")

    def fake(svg, png, long_edge):
        assert long_edge == 2000
        png.write_bytes(_png(3, 4))
        return {"backend": "resvg-py (in-process)", "width": 3, "height": 4}

    monkeypatch.setattr(etch_svg_raster, "rasterize", fake)
    check = {"passed": True, "checked_points": 9, "worst_mils": 0.01}
    files = [{"file": "s--sch-region-u500.svg", "render_backend": "native SVG", "pixel_mapping": {"mapping_check": check}},
             {"file": "other.png"}]
    used = {"s--sch-region-u500.svg", "other.png"}
    added = etch_render_doc._rasterize_svgs(files, tmp_path, used, 2000)
    assert files[0]["mapping_check"] == check and files[0]["raster"]["file"] == "s--sch-region-u500.png"
    assert added == [{"file": "s--sch-region-u500.png", "rasterized_from": "s--sch-region-u500.svg",
                      "sha256": etch_render_doc.etch_daily.sha256_file(tmp_path / "s--sch-region-u500.png"),
                      "raster_backend": "resvg-py (in-process)", "width": 3, "height": 4, "render_backend": "native SVG"}]


@pytest.mark.skipif(shutil.which("rsvg-convert") is None, reason="rsvg-convert not installed")
def test_rsvg_convert_fallback_renders_real_png(tmp_path, monkeypatch):
    real_import = builtins.__import__
    monkeypatch.setattr(builtins, "__import__", lambda name, *a, **k: (_ for _ in ()).throw(ImportError(name))
                        if name == "resvg_py" else real_import(name, *a, **k))
    real_which = shutil.which
    monkeypatch.setattr(shutil, "which", lambda name: None if name == "uv" else real_which(name))
    svg = tmp_path / "crop.svg"
    svg.write_text(CROP, encoding="utf-8")
    result = etch_svg_raster.rasterize(svg, tmp_path / "crop.png", 400)
    assert result == {"backend": "rsvg-convert", "width": 255, "height": 400}


def _external_only(monkeypatch, run):
    """resvg_py not importable; uv and rsvg-convert 'on PATH' (uv is never used); subprocess.run replaced by ``run``."""
    real_import = builtins.__import__
    monkeypatch.setattr(builtins, "__import__", lambda name, *a, **k: (_ for _ in ()).throw(ImportError(name))
                        if name == "resvg_py" else real_import(name, *a, **k))
    monkeypatch.setattr(shutil, "which", lambda name: "/usr/bin/" + name)
    monkeypatch.setattr(etch_svg_raster.subprocess, "run", run)


def _rsvg_writes(width, height, calls):
    def run(argv, **kwargs):
        calls.append(argv)
        if argv[0] == "uv":
            raise subprocess.TimeoutExpired(argv, kwargs["timeout"])
        out = argv[argv.index("-o") + 1]
        with open(out, "wb") as handle:
            handle.write(_png(width, height))
        return subprocess.CompletedProcess(argv, 0, "", "")
    return run


def test_missing_resvg_falls_through_to_rsvg_convert_without_uv(tmp_path, monkeypatch):
    # CROP viewBox 8960 x 14080 (portrait), long edge 160: width = round(160 * 8960 / 14080) = round(101.82) = 102.
    calls = []
    _external_only(monkeypatch, _rsvg_writes(102, 160, calls))
    svg = tmp_path / "crop.svg"
    svg.write_text(CROP, encoding="utf-8")
    result = etch_svg_raster.rasterize(svg, tmp_path / "crop.png", 160)
    assert result == {"backend": "rsvg-convert", "width": 102, "height": 160}
    assert [argv[0] for argv in calls] == ["rsvg-convert"]                   # no runtime `uv run --with` download
    assert calls[0][1:5] == ["-w", "102", "-h", "160"]


def test_backend_timeout_and_vanished_executable_are_reasons(tmp_path, monkeypatch):
    def run(argv, **kwargs):
        if argv[0] == "uv":
            raise subprocess.TimeoutExpired(argv, kwargs["timeout"])
        raise FileNotFoundError(2, "No such file or directory", argv[0])
    _external_only(monkeypatch, run)
    svg = tmp_path / "crop.svg"
    svg.write_text(CROP, encoding="utf-8")
    result = etch_svg_raster.rasterize(svg, tmp_path / "crop.png", 160, timeout=7.5)
    assert result["backend"] is None
    assert "rsvg-convert: FileNotFoundError" in result["reason"] and "uv" not in result["reason"]
    assert sorted(p.name for p in tmp_path.iterdir()) == ["crop.svg"]


def test_png_of_wrong_size_is_rejected(tmp_path, monkeypatch):
    # Requested 102 x 160 (see above); a backend that writes 100 x 160 must not be published.
    _external_only(monkeypatch, _rsvg_writes(100, 160, []))
    svg = tmp_path / "crop.svg"
    svg.write_text(CROP, encoding="utf-8")
    result = etch_svg_raster.rasterize(svg, tmp_path / "crop.png", 160)
    assert result == {"backend": None, "reason": "rsvg-convert wrote 100x160 px, requested 102x160 px"}
    assert not (tmp_path / "crop.png").exists()


def test_no_download_env_is_accepted_and_a_no_op(tmp_path, monkeypatch):
    svg = tmp_path / "crop.svg"
    svg.write_text(CROP, encoding="utf-8")
    monkeypatch.setitem(sys.modules, "resvg_py", None)                      # in-process backend unavailable
    monkeypatch.setattr(shutil, "which", lambda name: "/usr/bin/" + name if name == "uv" else None)
    monkeypatch.setattr(etch_svg_raster, "_run_backend", lambda *a: pytest.fail("no external download backend exists"))
    monkeypatch.setenv("ETCH_NO_DOWNLOAD", "1")
    result = etch_svg_raster.rasterize(svg, tmp_path / "crop.png")
    assert result["backend"] is None and "resvg_py not importable" in result["reason"]


def test_altium_hairlines_render_one_device_pixel_wide():
    # Altium writes Smallest lines as non-scaling 0.5 px and no-ERC crosses as "1px"; resvg ignores the
    # vector effect, so both used to come out at a small fraction of a pixel and vanished (wires, power-port
    # glyphs, no-ERC crosses, title block). They must be one device pixel, in viewBox units.
    from etch_for_altium.etch_svg_raster import device_pixel_hairlines
    svg = ('<svg viewBox="0 -48640 73600 48640" xmlns="http://www.w3.org/2000/svg">'
           '<line stroke-width="0.5px" vector-effect="non-scaling-stroke"/>'
           '<line stroke-width="1px"/><line stroke-width="64px"/></svg>')
    out = device_pixel_hairlines(svg, 2400)
    unit = 73600 / 2400
    assert "non-scaling-stroke" not in out
    assert out.count(f'stroke-width="{unit:.4g}"') == 2
    assert 'stroke-width="64px"' in out  # Small and wider stay as Altium wrote them
