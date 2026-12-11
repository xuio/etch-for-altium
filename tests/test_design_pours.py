"""POUR-WRITE1: Board.pours() compiles to <board>.pours.json (design.pcb polygon resources + manager order), offline."""
from __future__ import annotations

import hashlib
from pathlib import Path

import pytest

from etch_for_altium.design import DesignError, Pour, board_margin
from etch_for_altium.design.compiler import compile_design, content_hash, load_design, split_documents
from etch_for_altium.design.pours import MANAGER_ADDRESS, POUR_PLAN_SCHEMA, pour_address
from etch_for_altium.etch_lengths import coord_to_nm, nm_to_coord

ROOT = Path(__file__).resolve().parents[1]
BENCH1 = ROOT / "examples/test-boards/bench1"
HERE = Path(__file__).read_text(encoding="utf-8").splitlines()
MM = 1_000_000


def S(nm: int) -> int:
    return coord_to_nm(nm_to_coord(nm))


def _board():
    return load_design(str(BENCH1 / "bench1.py"))


def _line(marker: str) -> int:
    hits = [i for i, text in enumerate(HERE, 1) if marker in text and "_line(" not in text]
    assert len(hits) == 1, marker
    return hits[0]


def test_pours_emit_the_pour_plan_with_the_board_margin_inset():
    board = _board()
    board.pours = lambda: [
        Pour("GND_BOTTOM", net="GND", layer="Bottom Layer", outline=board_margin("0.5mm"), order=1),  # mark-gnd
        Pour("V33_TOP", net="+3V3", layer="Top Layer", polygon=[("5mm", "5mm"), ("15mm", "5mm"), ("15mm", "10mm")],
             order=2, neck_width=None),
    ]
    ir = compile_design(board, source_root=str(BENCH1))
    doc = split_documents(ir)["Bench1.pours.json"]
    assert doc["schema"] == POUR_PLAN_SCHEMA and doc["status"] == "declared" and doc["board"] == "Bench1"
    gnd, v33 = doc["polygons"]
    assert gnd["address"] == "pcb/polygon/" + hashlib.sha256(b"pour:gnd_bottom").hexdigest()[:20]
    assert gnd["address"] == pour_address("GND_Bottom") and gnd["resource_type"] == "polygon"
    assert gnd["net_name"] == "GND" and gnd["spec"]["layer_name"] == "Bottom Layer"
    got = [s["vertex_nm"] for s in gnd["spec"]["boundary"]]  # inset from the outline as Altium holds it (lattice)
    want = [[MM // 2, MM // 2], [39 * MM + MM // 2, MM // 2], [39 * MM + MM // 2, 29 * MM + MM // 2],
            [MM // 2, 29 * MM + MM // 2]]
    assert all(abs(g - w) <= 3 and S(g) == g for gv, wv in zip(got, want, strict=True) for g, w in zip(gv, wv))
    assert all(s["kind"] == "line" for s in gnd["spec"]["boundary"])
    assert gnd["spec"]["pour_settings"]["remove_dead"] is True
    assert v33["spec"]["pour_settings"]["remove_narrow_necks"] is False
    assert [s["vertex_nm"] for s in v33["spec"]["boundary"]][0] == [5 * MM, 5 * MM]
    assert doc["polygon_manager"] == {"address": MANAGER_ADDRESS, "resource_type": "polygon-manager",
                                      "order": [gnd["address"], v33["address"]]}
    assert ir["source_map"]["pours.GND_BOTTOM"].endswith(f"test_design_pours.py:{_line('# mark-gnd')}")


@pytest.mark.parametrize("pours, code", [
    (lambda: [Pour("A", net="NOPE", layer="Top Layer", outline=board_margin("1mm"), order=1)], "POUR_NET_UNKNOWN"),
    (lambda: [Pour("A", net="GND", layer="GND1", outline=board_margin("1mm"), order=1)], "POUR_LAYER_INVALID"),
    (lambda: [Pour("A", net="GND", layer="Top Layer", outline=board_margin("1mm"), order=1),
              Pour("a", net="GND", layer="Bottom Layer", outline=board_margin("1mm"), order=2)], "POUR_DUPLICATE"),
    (lambda: [Pour("A", net="GND", layer="Top Layer", outline=board_margin("1mm"), order=2)], "POUR_ORDER_INVALID"),
    (lambda: [Pour("A", net="GND", layer="Top Layer", outline=board_margin("15mm"), order=1)], "POUR_MARGIN_TOO_LARGE"),
    (lambda: [Pour("A", net="GND", layer="Top Layer", polygon=[("0mm", "0mm"), ("50mm", "0mm"), ("0mm", "5mm")], order=1)],
     "POUR_OUTSIDE_OUTLINE"),
])
def test_pour_check_findings_are_refused(pours, code):
    board = _board()
    board.pours = pours
    with pytest.raises(DesignError) as e:
        compile_design(board, source_root=str(BENCH1))
    assert e.value.code == "DESIGN_CHECK_FAILED"
    assert [f["code"] for f in e.value.findings] == [code]


@pytest.mark.parametrize("make", [
    lambda: Pour("", net="GND", layer="Top Layer", outline=board_margin("1mm"), order=1),
    lambda: Pour("A", net="GND", layer="Top Layer", order=1),
    lambda: Pour("A", net="GND", layer="Top Layer", outline=board_margin("1mm"), order=1, hatch="hatched"),
])
def test_bad_pour_arguments_are_refused_at_the_call(make):
    with pytest.raises(DesignError) as e:
        make()
    assert e.value.code == "POUR_INVALID"


def test_board_without_pours_emits_no_pour_file_and_keeps_its_hash():
    ir = compile_design(_board(), source_root=str(BENCH1))
    assert "pours" not in ir and "Bench1.pours.json" not in split_documents(ir)
    assert ir["content_hash"] == content_hash({k: v for k, v in ir.items() if k not in ("content_hash", "source_map")})
