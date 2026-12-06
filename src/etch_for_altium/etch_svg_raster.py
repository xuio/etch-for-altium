"""Client-side SVG -> PNG for native-SVG captures (schematic region/part crops from Export_ToSvg).

Runs where etch runs (the client); never on the host. Backends, in order:
1. ``resvg_py`` in this interpreter (a normal dependency of etch-for-altium, installed with it);
2. ``rsvg-convert`` on PATH (optional fallback).
Nothing is downloaded at run time. ``ETCH_NO_DOWNLOAD`` is still accepted and is a no-op.
The SVG is always kept; when no backend works the result says why and no PNG is written.
"""
from __future__ import annotations

import re
import shutil
import subprocess
from pathlib import Path

DEFAULT_LONG_EDGE = 1600
MAX_LONG_EDGE = 8192
_ROOT = re.compile(r"<svg\b[^>]*>", re.IGNORECASE)
_VIEWBOX = re.compile(r"""\bviewBox\s*=\s*["']\s*([-\d.eE+]+)[\s,]+([-\d.eE+]+)[\s,]+([-\d.eE+]+)[\s,]+([-\d.eE+]+)\s*["']""")
_SIZE_ATTR = re.compile(r"""\s+(width|height)\s*=\s*["'][^"']*["']""", re.IGNORECASE)
RESVG_REQUIREMENT = "resvg-py>=0.5,<0.6"   # 0.5 API: svg_to_bytes(svg_path=...); pinned in pyproject.toml


def pixel_size(svg_text: str, long_edge: int = DEFAULT_LONG_EDGE) -> tuple[int, int]:
    """Output size from the root viewBox aspect: the longer side gets ``long_edge`` px."""
    root = _ROOT.search(svg_text)
    box = _VIEWBOX.search(root.group(0)) if root else None
    if box is None:
        raise ValueError("SVG root has no viewBox; cannot size the raster")
    width, height = abs(float(box.group(3))), abs(float(box.group(4)))
    if width <= 0 or height <= 0:
        raise ValueError(f"SVG viewBox is degenerate ({width} x {height})")
    edge = max(16, min(int(long_edge), MAX_LONG_EDGE))
    if width >= height:
        return edge, max(1, round(edge * height / width))
    return max(1, round(edge * width / height)), edge


# Altium's SVG export writes stroke widths in viewBox units ("64px" = Small on a schematic), except its
# thinnest lines: "Smallest" comes out as a 0.5 px hairline with vector-effect="non-scaling-stroke" and
# no-ERC crosses as "1px". resvg ignores that vector effect, so all of these rendered at a small fraction of
# a device pixel: wires, power-port glyphs, no-ERC crosses, body outlines and the title block vanished.
# Altium's own screen and print never draw a line thinner than one device pixel; do the same.
_STROKE = re.compile(r"""stroke-width\s*=\s*(["'])([\d.]+)px\1(\s+vector-effect\s*=\s*(["'])non-scaling-stroke\4)?""")


def device_pixel_hairlines(svg_text: str, width_px: int) -> str:
    """Every stroke thinner than one device pixel at ``width_px`` drawn as one device pixel (viewBox units)."""
    root = _ROOT.search(svg_text)
    box = _VIEWBOX.search(root.group(0)) if root else None
    if box is None or width_px <= 0:
        return svg_text
    unit = abs(float(box.group(3))) / width_px

    def widen(match: re.Match) -> str:
        width = float(match.group(2)) * (unit if match.group(3) else 1.0)
        return match.group(0) if width >= unit and not match.group(3) else f'stroke-width="{max(width, unit):.4g}"'
    return _STROKE.sub(widen, svg_text)


def pixel_sized_svg(svg_text: str, width_px: int, height_px: int) -> str:
    """Same SVG with the root width/height in px (resvg-py 0.5 refuses mm sizes); the viewBox is untouched."""
    svg_text = device_pixel_hairlines(svg_text, width_px)
    root = _ROOT.search(svg_text)
    if root is None:
        raise ValueError("SVG has no root element")
    tag = _SIZE_ATTR.sub("", root.group(0))
    tag = tag[:4] + f' width="{width_px}" height="{height_px}"' + tag[4:]
    return svg_text[:root.start()] + tag + svg_text[root.end():]


def _png_size(path: Path) -> tuple[int, int] | None:
    head = path.read_bytes()[:24] if path.is_file() else b""
    if len(head) < 24 or head[:8] != b"\x89PNG\r\n\x1a\n":
        return None
    return int.from_bytes(head[16:20], "big"), int.from_bytes(head[20:24], "big")


def _run_backend(label: str, argv: list[str], timeout: float, reasons: list[str]) -> bool:
    """One external backend; a timeout, a vanished executable or a non-zero exit is a reason, never an abort."""
    try:
        run = subprocess.run(argv, capture_output=True, text=True, timeout=timeout, check=False)
    except subprocess.TimeoutExpired:
        reasons.append(f"{label}: timed out after {timeout:g} s")
        return False
    except (subprocess.SubprocessError, OSError) as exc:
        reasons.append(f"{label}: {type(exc).__name__}: {exc}")
        return False
    if run.returncode == 0:
        return True
    reasons.append(f"{label}: " + (run.stderr.strip().splitlines() or ["exit %d" % run.returncode])[-1])
    return False


def rasterize(svg: Path, png: Path, long_edge: int = DEFAULT_LONG_EDGE, *, timeout: float = 180.0) -> dict:
    """Render ``svg`` to ``png``. Returns {"backend", "width", "height"} or {"backend": None, "reason"}."""
    text = svg.read_text(encoding="utf-8")
    width, height = pixel_size(text, long_edge)
    sized = png.with_name(png.stem + ".px.svg")
    sized.write_text(pixel_sized_svg(text, width, height), encoding="utf-8")
    reasons = []
    try:
        try:
            import resvg_py  # type: ignore[import-not-found]
            png.write_bytes(bytes(resvg_py.svg_to_bytes(svg_path=str(sized))))
            backend = "resvg-py (in-process)"
        except ImportError:
            backend = None
            reasons.append(f"resvg_py not importable (reinstall etch-for-altium; it pins {RESVG_REQUIREMENT})")
        except Exception as exc:  # noqa: BLE001 - backend failure is reported, next backend tried
            backend = None
            reasons.append(f"resvg_py: {exc}")
        if backend is None and shutil.which("rsvg-convert"):
            if _run_backend("rsvg-convert", ["rsvg-convert", "-w", str(width), "-h", str(height), "-o", str(png), str(sized)],
                            timeout, reasons):
                backend = "rsvg-convert"
    finally:
        sized.unlink(missing_ok=True)
    if backend is None:
        png.unlink(missing_ok=True)
        return {"backend": None, "reason": "; ".join(reasons) or "no SVG rasterizer (resvg-py, rsvg-convert) available"}
    size = _png_size(png)
    if size is None:
        png.unlink(missing_ok=True)
        return {"backend": None, "reason": f"{backend} wrote no valid PNG"}
    if size != (width, height):
        png.unlink(missing_ok=True)
        return {"backend": None, "reason": f"{backend} wrote {size[0]}x{size[1]} px, requested {width}x{height} px"}
    return {"backend": backend, "width": size[0], "height": size[1]}
