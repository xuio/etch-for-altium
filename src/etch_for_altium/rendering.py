from __future__ import annotations

import json
from datetime import datetime, timezone
from html import escape
from pathlib import Path

from .artifacts import artifact_record, atomic_json, sha256

# Bump when inspect_png's fields or thresholds change: older manifests stop being reused.
INSPECTION_VERSION = 2  # 2: salient_components_error / inspection_error say why a check failed


def inspect_png(path: Path) -> dict:
    """Return conservative pixel QA without changing the source image."""
    result = {**artifact_record(path), "blank": None, "content_fraction": None,
              "content_bounds": None, "perceptual_hash": None,
              "edge_margin_px": None, "possibly_clipped": None,
              "salient_components": None, "frame_likely": None,
              "content_center_offset_fraction": None}
    try:
        from PIL import Image, ImageChops
    except ImportError:
        return result
    try:
        with Image.open(path) as source:
            image = source.convert("RGB")
            # Background per row (mean of the left and right edge pixel): Altium's own workspace may be a
            # vertical gradient (its 3D view configuration), so one corner colour is not the background.
            edges = ImageChops.add(image.crop((0, 0, 1, image.height)), image.crop((image.width - 1, 0, image.width, image.height)), scale=2.0)
            background = edges.resize(image.size, Image.NEAREST)
            difference = ImageChops.difference(image, background)
            # Ignore low-contrast editor grid/antialiasing noise. Treating any
            # changed pixel as content makes every gridded Altium canvas appear
            # clipped at all four edges.
            salient = difference.convert("L").point(lambda value: 255 if value > 40 else 0)
            bbox = salient.getbbox()
            result["blank"] = bbox is None
            if bbox:
                area = (bbox[2] - bbox[0]) * (bbox[3] - bbox[1])
                result["content_fraction"] = area / (image.width * image.height)
                result["content_bounds"] = list(bbox)
                margins = [bbox[0], bbox[1], image.width - bbox[2], image.height - bbox[3]]
                result["edge_margin_px"] = margins
                result["possibly_clipped"] = min(margins) <= 1
                result["content_center_offset_fraction"] = [
                    ((bbox[0] + bbox[2]) / 2 - image.width / 2) / image.width,
                    ((bbox[1] + bbox[3]) / 2 - image.height / 2) / image.height]
                # Count meaningful disconnected islands after suppressing tiny
                # grid/antialias fragments. This catches missing pad banks and
                # nearly-empty single-layer captures without interpreting CAD.
                try:
                    from PIL import ImageFilter
                    labels = salient.filter(ImageFilter.MaxFilter(3))
                    seen = set(); components = []
                    pix = labels.load()
                    for y in range(0, image.height, 2):
                        for x in range(0, image.width, 2):
                            if pix[x, y] == 0 or (x, y) in seen: continue
                            stack = [(x, y)]; seen.add((x, y)); count = 0
                            while stack:
                                px, py = stack.pop(); count += 1
                                for nx, ny in ((px-2,py),(px+2,py),(px,py-2),(px,py+2)):
                                    if 0 <= nx < image.width and 0 <= ny < image.height and pix[nx,ny] and (nx,ny) not in seen:
                                        seen.add((nx,ny)); stack.append((nx,ny))
                            if count >= 6: components.append(count)
                    result["salient_components"] = len(components)
                except (ImportError, ValueError, OSError, MemoryError) as error:
                    # salient_components stays null; say why instead of silently dropping the check
                    result["salient_components_error"] = f"{type(error).__name__}: {error}"
                border_fraction = sum(margin <= 2 for margin in margins) / 4
                result["frame_likely"] = border_fraction >= .75 and result["content_fraction"] >= .8
            gray = image.resize((17, 16)).convert("L")
            pixels = list(gray.get_flattened_data() if hasattr(gray, "get_flattened_data") else gray.getdata())
            bits = []
            for y in range(16):
                row = pixels[y * 17:(y + 1) * 17]
                bits.extend(a > b for a, b in zip(row, row[1:]))
            result["perceptual_hash"] = f"{sum(int(bit) << i for i, bit in enumerate(bits)):064x}"
    except Exception as error:    # an unreadable or odd capture: QA fields stay null, the reason is recorded
        result["inspection_error"] = f"{type(error).__name__}: {error}"
    return result


def inspect_pngs(paths: list[Path], manifest: Path | None = None) -> list[dict]:
    """``inspect_png`` for each path, reusing an earlier manifest's record when the image is unchanged.

    The pixel QA is pure Python (~0.15 s per capture), so a warm 150-capture render
    would otherwise spend 20 s re-inspecting images the host served from its cache.
    """
    previous: dict[str, dict] = {}
    try:
        prior = json.loads(manifest.read_text(encoding="utf-8")) if manifest and manifest.is_file() else {}
        if prior.get("inspection_version") == INSPECTION_VERSION:
            previous = {record["artifact"]["path"]: record["artifact"] for record in prior.get("captures") or []
                        if isinstance(record.get("artifact"), dict) and record["artifact"].get("path")}
    except (OSError, ValueError, KeyError, TypeError, AttributeError):
        previous = {}
    results = []
    for path in paths:
        record = previous.get(str(path))
        if record and record.get("perceptual_hash") is not None and record.get("sha256") == sha256(path):
            results.append(record)
        else:
            results.append(inspect_png(path))
    return results


def validate_render_records(records: list[dict], *, framed_document: bool = False) -> dict:
    findings = []
    for record in records:
        artifact = record["artifact"]; name = artifact.get("name", record.get("label"))
        if artifact.get("blank") is True:
            findings.append({"code": "blank-capture", "capture": name})
        if artifact.get("possibly_clipped") is True:
            findings.append({"code": "content-touches-capture-edge", "capture": name,
                             "severity": "warning" if framed_document else "error",
                             "edge_margin_px": artifact.get("edge_margin_px")})
    errors = [item for item in findings if item.get("severity", "error") == "error"]
    return {"passed": not errors, "capture_count": len(records), "findings": findings,
            "error_count": len(errors), "warning_count": len(findings) - len(errors)}


def write_gallery(root: Path, title: str, records: list[dict]) -> Path:
    cards = []
    for record in records:
        name = escape(record["artifact"]["name"])
        label = escape(record.get("label", name))
        cards.append(
            f'<figure><a href="{name}"><img loading="lazy" src="{name}" alt="{label}"></a>'
            f'<figcaption>{label}</figcaption></figure>')
    page = """<!doctype html><meta charset="utf-8"><title>{title}</title>
<style>body{{font:14px system-ui;margin:20px;background:#222;color:#eee}}
main{{display:grid;grid-template-columns:repeat(auto-fill,minmax(360px,1fr));gap:16px}}
figure{{margin:0;padding:10px;background:#333}}img{{width:100%;height:300px;object-fit:contain;background:#fff}}
figcaption{{overflow-wrap:anywhere;margin-top:8px}}</style><h1>{title}</h1><main>{cards}</main>""".format(
        title=escape(title), cards="".join(cards))
    target = root / "index.html"
    target.write_text(page, encoding="utf-8")
    return target


def write_render_manifest(root: Path, payload: dict, records: list[dict], *, strict: bool = True) -> Path:
    """Write ``manifest.json``; with ``strict`` (default) quality errors raise after writing.

    Daily ``etch render`` passes ``strict=False`` so findings become warnings in
    the manifest instead of failing a long render; ``--strict``/``--release`` raise.
    """
    quality = validate_render_records(records, framed_document=payload.get("kind") == "pcbdoc")
    quality["strict"] = strict
    manifest = {
        "schema": 2,
        "inspection_version": INSPECTION_VERSION,
        "generated_utc": datetime.now(timezone.utc).isoformat(),
        **payload,
        "captures": records,
        "quality": quality,
    }
    target = root / "manifest.json"
    atomic_json(target, manifest)
    if strict and not quality["passed"]:
        raise RuntimeError("native render quality gate failed: " + ", ".join(
            item["code"] for item in quality["findings"]))
    return target
