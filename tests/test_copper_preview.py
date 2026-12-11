"""`etch copper preview`: SVG ids/nets, Altium colours, crop size + region, violation numbering = check rows."""
from __future__ import annotations

import json
import re

import pytest

from etch_for_altium import copper_check, copper_preview, etch_cli
from etch_for_altium.etch_lengths import LengthError
from test_copper_check import BOT, pad, tr, via, write


def _board(tmp_path):
    """Net A on top (with a via to bottom), net B 0.1 mm from A on top: one Clearance row at a known spot."""
    nets = {"A": [tr((0, 0), (5, 0)), via(5, 0), tr((5, 0), (5, 3), layer=BOT)],
            "B": [tr((0, 0.3), (3, 0.3), w=0.2)]}
    pads = [pad("U1.1", "A", 0, 0), pad("U1.2", "B", 0, 0.9), pad("J1.1", "B", 3, 0.9)]
    return write(tmp_path, nets, pads)


def _check(tmp_path, cp, xp):
    out = tmp_path / "check-full.json"
    reply = copper_check.check_files([cp], [xp], out=str(out))
    assert reply["blocking"] >= 1
    return out


def test_svg_ids_nets_and_layers(tmp_path):
    cp, xp = _board(tmp_path)
    value = copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), rasterize=False)
    svg = (tmp_path / "o" / "preview.svg").read_text()
    assert 'data-id="A:track#0" data-net="A" data-layer="Top Layer"' in svg
    assert 'data-id="A:track#2" data-net="A" data-layer="Bottom Layer"' in svg
    assert 'data-id="A:via@5.000,0.000" data-net="A"' in svg
    assert 'data-id="U1.2" data-net="B"' in svg and ">2</text>" in svg  # pad name drawn
    assert value["counts"] == {"track": 3, "via": 1, "pad": 3}
    ids = re.findall(r'class="copper">(.*?)</g>', svg, re.S)[0]
    assert len(re.findall(r'data-id="([^"]+)"', ids)) == len(set(re.findall(r'data-id="([^"]+)"', ids)))


def test_altium_layer_colours(tmp_path):
    cp, xp = _board(tmp_path)
    copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), rasterize=False)
    svg = (tmp_path / "o" / "preview.svg").read_text()
    assert re.search(r'stroke="#FF0000"[^>]*data-id="A:track#0"', svg)
    assert re.search(r'stroke="#0000FF"[^>]*data-id="A:track#2"', svg)
    assert re.search(r'fill="#C0C0C0" data-id="A:via@', svg)
    assert copper_preview.colour("Top Layer", []) == "#FF0000" and copper_preview.colour("Bottom Layer", []) == "#0000FF"
    assert 'fill="#000000"' in svg  # Altium board background


def test_region_crop_size_and_mapping(tmp_path):
    cp, xp = _board(tmp_path)
    value = copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), region="1mm,-1mm,4mm,1mm",
                                         rasterize=False)
    crop = value["crops"][0]
    assert crop["name"] == "region" and crop["region_mm"] == [1.0, -1.0, 4.0, 1.0]
    assert crop["mm_per_px"] == round(3 / 1024, 6)
    head = (tmp_path / "o" / "region.svg").read_text().splitlines()[0]
    assert 'viewBox="1 -1 3 2"' in head and 'width="1024" height="683"' in head
    assert 'data-step-mm="0.2"' in (tmp_path / "o" / "region.svg").read_text()


def test_region_png_is_1024(tmp_path):
    pytest.importorskip("resvg_py")
    from PIL import Image
    cp, xp = _board(tmp_path)
    value = copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), region="0mm,-1mm,2mm,1mm")
    with Image.open(value["crops"][0]["png"]) as im:
        assert im.size == (1024, 1024)
        assert im.getpixel((512, 1023 - 512))[:3] == (255, 0, 0)  # (1 mm, 0 mm) is on the top track


def test_bare_region_refused(tmp_path):
    cp, xp = _board(tmp_path)
    with pytest.raises(LengthError) as exc:
        copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), region="1,2,3,4", rasterize=False)
    assert exc.value.code == "BARE_LENGTH"


def test_violation_numbers_match_check_rows(tmp_path):
    cp, xp = _board(tmp_path)
    full = _check(tmp_path, cp, xp)
    rows = json.loads(full.read_text())["rows"]
    value = copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), check=str(full),
                                         focus_violations=True, rasterize=False)
    svg = (tmp_path / "o" / "preview.svg").read_text()
    marked = [n for n, r in enumerate(rows, 1) if r.get("at_mm")]
    assert value["markers"] == len(marked)
    for n in marked:
        x, y = rows[n - 1]["at_mm"]
        assert re.search(rf'<circle cx="{x:g}" cy="{-y:g}" [^>]*data-row="{n}" data-class="{rows[n - 1]["class"]}"', svg)
    assert [c["row"] for c in value["crops"]] == marked
    clr = next(n for n, r in enumerate(rows, 1) if r["class"] == "Clearance")
    for obj in rows[clr - 1]["objects"]:
        assert re.search(rf'data-id="{re.escape(obj)}"[^>]*data-violation="[^"]*\b{clr}\b', svg), obj


def test_top_reply_numbering(tmp_path):
    cp, xp = _board(tmp_path)
    reply = copper_check.check_files([cp], [xp], top=2)
    path = tmp_path / "check.json"; path.write_text(json.dumps(reply))
    copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), check=str(path), rasterize=False)
    svg = (tmp_path / "o" / "preview.svg").read_text()
    assert sorted(set(re.findall(r'<circle [^>]*data-row="(\d+)"', svg))) == [str(n) for n, r in
                                                                            enumerate(reply["top"], 1) if r["at_mm"]]


def test_focus_net_and_errors(tmp_path):
    cp, xp = _board(tmp_path)
    value = copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), focus_net=["B"], margin="0.5mm",
                                         layer=["Top Layer"], rasterize=False)
    crop = value["crops"][0]
    assert crop["net"] == "B" and crop["region_mm"] == [-0.8, -0.3, 3.8, 1.7]
    assert "Bottom Layer" not in (tmp_path / "o" / "net-B.svg").read_text().split('class="copper"')[1]
    with pytest.raises(copper_preview.CopperPreviewError) as exc:
        copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), focus_net=["NOPE"], rasterize=False)
    assert exc.value.code == "COPPER_PREVIEW_NET_UNKNOWN"
    with pytest.raises(copper_preview.CopperPreviewError) as exc:
        copper_preview.preview_files([cp], [xp], out_dir=str(tmp_path / "o"), layer=["Mid-Layer 9"], rasterize=False)
    assert exc.value.code == "COPPER_PREVIEW_LAYER_UNKNOWN"


def test_cli(tmp_path, capsys):
    cp, xp = _board(tmp_path)
    out = tmp_path / "cli"
    assert etch_cli.main(["copper", "preview", cp, "--context", xp, "--out", str(out), "--region",
                          "0mm,0mm,2mm,1mm", "--no-png"]) == 0
    reply = json.loads(capsys.readouterr().out)
    assert reply["schema"] == copper_preview.SCHEMA and (out / "region.svg").is_file()
    assert etch_cli.main(["copper", "preview", cp, "--context", xp, "--out", str(out), "--region", "0,0,2,1"]) == 2
