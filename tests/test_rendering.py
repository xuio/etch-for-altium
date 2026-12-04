import json

import pytest

from etch_for_altium import rendering

Image = pytest.importorskip("PIL.Image")


def _png(path, box):
    image = Image.new("RGB", (64, 48), (255, 255, 255))
    for x in range(box[0], box[2]):
        for y in range(box[1], box[3]):
            image.putpixel((x, y), (0, 0, 0))
    image.save(path)
    return path


def _manifest(root, paths):
    records = [{"artifact": artifact, "label": artifact["name"]} for artifact in rendering.inspect_pngs(paths)]
    return rendering.write_render_manifest(root, {"kind": "pcblib"}, records, strict=False)


def test_unchanged_captures_reuse_the_previous_manifest(tmp_path, monkeypatch):
    first = _png(tmp_path / "a.png", (10, 10, 30, 30))
    second = _png(tmp_path / "b.png", (20, 5, 40, 25))
    manifest = _manifest(tmp_path, [first, second])
    _png(second, (5, 5, 50, 40))  # b.png changed since the manifest was written
    inspected = []
    real = rendering.inspect_png
    monkeypatch.setattr(rendering, "inspect_png", lambda path: inspected.append(path.name) or real(path))

    results = rendering.inspect_pngs([first, second], manifest)

    assert inspected == ["b.png"]
    assert results[0]["content_bounds"] == [10, 10, 30, 30]
    assert results[1]["content_bounds"] == [5, 5, 50, 40]


def test_manifest_from_another_inspection_version_is_not_reused(tmp_path, monkeypatch):
    capture = _png(tmp_path / "a.png", (10, 10, 30, 30))
    manifest = _manifest(tmp_path, [capture])
    data = json.loads(manifest.read_text())
    data["inspection_version"] = rendering.INSPECTION_VERSION - 1
    manifest.write_text(json.dumps(data))
    inspected = []
    monkeypatch.setattr(rendering, "inspect_png", lambda path: inspected.append(path.name) or {})

    rendering.inspect_pngs([capture], manifest)

    assert inspected == ["a.png"]
