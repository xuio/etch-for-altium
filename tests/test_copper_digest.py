"""DIGEST-1: `etch copper digest` / `etch copper freemap` over BENCH1 replies (routing context + pull-copper)."""
from __future__ import annotations

import json
import math
from pathlib import Path

import pytest

from etch_for_altium import copper_digest as cd
from etch_for_altium import etch_cli

FIX = Path(__file__).parent / "fixtures" / "copper_digest"
CTX, CU = str(FIX / "bench1-context.json"), str(FIX / "bench1-copper.json")
MM = 1_000_000
U1_NORTH = [24 * MM, 18 * MM, 36 * MM, 20 * MM]


@pytest.fixture(scope="module")
def board():
    return cd.load_files(CTX, CU)


def test_digest_fits_2kb_and_names_the_board(board):
    text = cd.digest(board)
    assert len(text.encode()) <= cd.DIGEST_BYTES
    assert "layers Top Layer(S) GND1(P) GND2(P) Bottom Layer(S)" in text
    assert "clearance 0.15mm[Clearance]" in text and "U1@" in text and " TH " in text
    assert "GND[38t/39v open35]" in text and "VBUS[15t/3v open5]" in text
    assert "CC1[7t/2v open?]: R1.2 X1.2" in text and "TRUNCATED" not in text


def test_digest_cut_is_marked(board):
    text = cd.digest(board, max_bytes=700)
    assert len(text.encode()) <= 700 and "TRUNCATED" in text


def test_queries_are_capped_and_marked(board):
    full = cd.query_region(board, [24 * MM, 17 * MM, 36 * MM, 21 * MM], limit=10_000).splitlines()
    capped = cd.query_region(board, [24 * MM, 17 * MM, 36 * MM, 21 * MM], limit=5).splitlines()
    assert len(full) > 6 and len(capped) == 6 and capped[-1].startswith(f"... +{len(full) - 5} more rows (TRUNCATED")
    u1 = cd.query_parts(board, ["u1"], limit=1000)
    assert u1.startswith("part U1@") and u1.count("\n  U1.") == 49
    nets = cd.query_nets(board, ["CC1", "OSC_IN"])
    assert "net CC1 [7t/2v open?]" in nets and "pad X1.2 CC1 Top" in nets and "  via " in nets
    with pytest.raises(cd.DigestInputError) as err:
        cd.query_nets(board, ["NOPE"])
    assert err.value.code == "DIGEST_UNKNOWN_NET"


def test_u1_cluster_context_in_one_call_under_3kb(board):
    text = cd.query_region(board, [24 * MM, 17 * MM, 36 * MM, 21 * MM], limit=cd.DEFAULT_LIMIT)
    assert len(text.encode()) < 3072 and "pad U1.44" in text


def _rows(text):
    out = {}
    for line in text.splitlines()[1:]:
        y, strip, *iv = line.split()
        out[float(y)] = (strip, [tuple(float(v) for v in s.split("-")) for s in iv if "-" in s])
    return out


def test_freemap_u1_north_strip_shows_the_known_gaps(board):
    text = cd.freemap(board, "Top Layer", U1_NORTH, 200_000)
    assert cd.estimate_tokens(text) < 500 and "clearance 0.15mm" in text
    rows = _rows(text)
    assert len(rows) == 11 and all(len(s) == cd.FREEMAP_COLS for s, _ in rows.values())
    # y 18.2: U1's north pad row (top edge 18.35 mm) + 0.25 mm reach blocks every centre between its pins
    assert not any(a < 32.4 and b > 26.5 for a, b in rows[18.2][1])
    # y 18.8: the channel between U1's pins and the caps above is open across the U1 span
    assert any(a <= 28.0 and b >= 32.0 for a, b in rows[18.8][1])
    # the own net's copper does not block: GND freemap is at least as free as the anonymous one
    gnd = _rows(cd.freemap(board, "top", U1_NORTH, 200_000, net="GND"))
    assert sum(s.count(".") for s, _ in gnd.values()) >= sum(s.count(".") for s, _ in rows.values())


def test_freemap_matches_brute_force_distance_on_a_synthetic_board():
    ctx = {"schema": cd.CONTEXT_SCHEMA, "units": "mm", "layers": {"columns": ["name", "kind"],
           "rows": [["Top Layer", "signal"], ["Bottom Layer", "signal"]]},
           "pads": {"columns": ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape"],
                    "rows": [["P1.1", "A", 2.0, 2.0, "Top Layer", 1.0, 0.5, 90, "rect"]]},
           "rules": {"clearance": {"columns": ["net", "gap", "rule"], "rows": [["A", 0.2, "C"]]}}}
    cu = {"resources": [{"net": "B", "members": [
        {"kind": "track", "layer": "Top Layer", "start_nm": [3_000_000, 1_000_000], "end_nm": [4_500_000, 3_000_000],
         "width_nm": 250_000},
        {"kind": "via", "at_nm": [1_000_000, 3_000_000], "diameter_nm": 600_000, "hole_diameter_nm": 300_000,
         "start_layer": "Top Layer", "stop_layer": "Bottom Layer"}]}]}
    b = cd.load(ctx, cu)
    width, gap, region = 100_000, 200_000, [0, 1 * MM, 5 * MM, 3 * MM]
    rows = _rows(cd.freemap(b, "Top Layer", region, width, gap, step=250_000))

    def seg(px, py, ax, ay, bx, by):
        t = max(0.0, min(1.0, ((px - ax) * (bx - ax) + (py - ay) * (by - ay)) / ((bx - ax) ** 2 + (by - ay) ** 2)))
        return math.hypot(px - ax - t * (bx - ax), py - ay - t * (by - ay))

    def legal(x, y):
        dx, dy = max(1.75 - x, 0, x - 2.25), max(1.5 - y, 0, y - 2.5)  # pad rotated 90: 0.5 x 1.0 mm
        return (math.hypot(dx, dy) >= 0.25 and math.hypot(x - 1, y - 3) >= 0.55
                and seg(x, y, 3, 1, 4.5, 3) >= 0.375)
    for y, (_, free) in rows.items():
        for i in range(1, 500):
            x = i * 0.01
            inside = any(a + 0.011 <= x <= b - 0.011 for a, b in free)
            if inside:
                assert legal(x, y), (x, y)
            elif not any(abs(x - e) < 0.011 for iv in free for e in iv):
                assert not legal(x, y) or not (0.011 < x < 4.989), (x, y)


def _cli(capsys, *argv):
    rc = etch_cli.main(list(argv))
    return rc, capsys.readouterr()


def test_cli_refuses_bare_lengths_and_unknown_layers(capsys):
    rc, out = _cli(capsys, "copper", "freemap", CTX, "--layer", "Top Layer", "--region", "24,18,36,20", "--width", "0.2mm")
    assert rc == 2 and "BARE_LENGTH" in out.out + out.err
    rc, out = _cli(capsys, "copper", "freemap", CTX, "--layer", "L9", "--region", "24mm,18mm,36mm,20mm", "--width", "0.2mm")
    assert rc == 2 and "DIGEST_UNKNOWN_LAYER" in out.out + out.err
    rc, out = _cli(capsys, "copper", "digest", str(FIX / "bench1-copper.json"))
    assert rc == 2 and "DIGEST_INPUT_INVALID" in out.out + out.err


def test_cli_out_writes_the_uncapped_rows(capsys, tmp_path):
    out_file = tmp_path / "region.txt"
    rc, out = _cli(capsys, "copper", "digest", CTX, "--copper", CU, "--region", "0mm,0mm,40mm,30mm", "--limit", "3",
                   "--out", str(out_file))
    assert rc == 0 and "TRUNCATED" in out.out and "TRUNCATED" not in out_file.read_text()
    assert len(out_file.read_text().splitlines()) > 100


def test_mcp_descriptors_exist():
    from etch_for_altium import etch_mcp_capabilities as caps
    text = json.dumps(sorted(k for k in dir(caps) if k.isupper()))
    assert text
    src = Path(caps.__file__).read_text()
    assert "'copper digest': _d('read'" in src and "'copper freemap': _d('read'" in src


def test_region_pages_walk_every_row_with_a_next_hint(board):
    region = [24 * MM, 17 * MM, 36 * MM, 21 * MM]
    full = cd.query_region(board, region, limit=10_000).splitlines()
    pages, page = [], 1
    while True:
        text = cd.query_region(board, region, limit=7, page=page).splitlines()
        body = [line for line in text if not line.startswith(("... +", "page "))]
        pages += body
        if not text[-1].startswith("... +"):
            break
        assert f"next: --page {page + 1}" in text[-1]
        page += 1
    assert pages == full and page == -(-len(full) // 7)
    assert cd.query_region(board, region, limit=7, page=2).splitlines()[0].startswith(f"page 2/{page}")
    with pytest.raises(cd.DigestInputError) as err:
        cd.query_region(board, region, limit=7, page=page + 1)
    assert err.value.code == "ARGUMENT_INVALID"


def test_cli_page_flag(capsys):
    rc, out = _cli(capsys, "copper", "digest", CTX, "--copper", CU, "--parts", "U1", "--limit", "10", "--page", "2")
    assert rc == 0 and out.out.startswith("page 2/") and "next: --page 3" in out.out
    rc, out = _cli(capsys, "copper", "digest", CTX, "--copper", CU, "--parts", "U1", "--page", "0")
    assert rc == 2 and "ARGUMENT_INVALID" in out.out + out.err
